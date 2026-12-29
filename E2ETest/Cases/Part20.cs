using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent;
using SKAgent.Core;
using SKAgent.Llm;
using SKAgent.Plugins;

// -----------------------------------------------------------------
// 离线用例：测试 3.370 – 3.400。来自会话 20261211-110721（48 分钟无 tool_result）、
// 20261211-152137、20261215-173934、20261223-085827 / 20261223-132530 与 20261224-114818：
//   3.370 进程已退出、子进程仍握管道 → 工具在数秒内返回，结果标注「管道占用」而不是「无输出」（P0/P1）；
//   3.371 后台任务同样有界结算：完成通知不会因为泵卡住而永远不发；
//   3.372 wait_command 单次上限收到 180 秒，超时文案说明「可以再等一次」（P2）；
//   3.373 压缩期间队列里有消息 → 开始行与结束行都说明「消息会送达」（P3）；
//   3.374 续聊标注异常结束的上一轮：最后一步、上下文占用、时间（P4）；
//   3.375 ProcessRunner（!Shell / git）的泵同样有界；
//   3.376 工具钩子（ToolHookRunner）的泵同样有界；
//   3.377 选项模态的「输入自定义回答」：高亮停在任意选项时打字也直接落进自定义行
//         （用户报告「选了自定义回答却无法打字」的根因是这些字符被静默丢弃）；
//   3.378 选项模态自定义回答改由下方输入栏编辑：裸 \x7f/\b 退格、光标移动/中间插入/Delete、
//         Home/End、左右键移光标不换题（Tab 换题）、Ctrl+U 清空、Enter 提交、↑/↓ 进出编辑态；
//   3.379 run_build 文件级无行列号错误（`ReconnectModal.razor.js : error BLAZOR106:`）与
//         中文自报条数（`1 个错误`）解析；失败却只解析出警告时附错误段/输出尾部兜底；
//   3.380 read_file 共享读被后台命令写句柄占用的日志；cmd-bg-/cmd-adopted- 日志的 shell 读取被拦时
//         提示改用 read_command_output；
//   3.381 轮末提醒本轮启动、结束时仍在运行的后台命令（PID/命令/停法，不杀进程）；
//   3.382 写/改文件被其它进程占用时，失败结果附可操作提示（list_commands / stop_command）；
//   3.383 WebSearchEndpoint 未配置时不注册也不暴露 web_search 工具（保留 http_get/http_post/web_fetch）；
//   3.384 view_image 的 path 与 extraPaths 重复时去重，重复项不占 4 张名额（会话 20261217-171859）；
//   3.385 临时目录还有文件时 TempClearedNote 改口（名字没对上 + 同词干文件提示 / 目录根未创建）；
//   3.386 SKAgent.md 写明「明显违法/造假诉求第一轮就拒绝」（20261217-171859 先配合侦察 45 步才拒绝）；
//   3.387 write_file / append_file / edit_file 写 .bat/.cmd 一律把换行归一为 CRLF（LF + 中文注释的
//         批处理在 cmd 下报 `'xpansion' 不是内部或外部命令`，会话 20261223-085827）；非批处理原样不动；
//   3.388 「未找到 PID」提示补「报错 PID 多是后台任务子进程 → list_commands 找根任务再 stop_command」，
//         并保持「未找到 PID 」失败前缀；MSB3027/MSB3021 构建输出被锁定给出可操作建议；
//   3.389 show_intent 新增 replaceGoal：用户换任务时可显式替换会话总目标；默认不覆盖（子步骤不能把
//         总目标写窄）；Schema 带 replaceGoal 布尔参数且非必填；
//   3.390 ToolNameResolver 跨产品工具名别名（Task/Bash/Read/Write/Edit）：只在原名落空时生效、
//         目标必须在当前清单里；原名精确命中优先，别名不抢已有工具。
//   3.391 工具未声明参数被静默忽略 → 结果尾部追加警告（MCP 工具豁免，绑定语义不变）；
//   3.392 UTF-8/GBK 混排进程输出逐行解码（DecodeMixedLines）+ dotnet test 中文汇总解析
//         + run_tests 失败措辞「测试失败」；
//   3.393 read_json_path 接受 JSONPath 根标记 $（$ / $.a.b / $[0]）；参数描述不变；
//   3.394 构建产物目录（bin/obj/dist/build/TestResults）在 pattern 或 path 明确指向时放行，
//         零结果说明按本次实际剪掉的依赖目录 / 构建产物目录动态生成；
//   3.395 项目可写技能根（<WorkingRoot>/.skagent/Skills）：create/edit/delete 落项目，
//         优先级 可写项目 > 资产 > .claude/skills > 用户级 > 插件，只读来源如实报错，签名扫描两个根；
//   3.396 扁平技能枚举跳过「含 SKILL.md 的技能目录」（资源 .md 不再被当成技能）；
//         frontmatter 多行 description（>- / | / 续行）在技能、命令、子代理、输出风格四处同口径；
//   3.397 用户级技能根 ~/.claude/skills：来源标注、只读、优先级低于项目；路径解析按显式参数；
//   3.398 技能变更工具判定（create/edit/delete/generate）+ 技能结果文本的失败/成功口径；
//   3.399 ComponentInventory 技能体检接入项目可写根 / .claude / 用户级三组新根，旧 9 参构造兼容；
//   3.400 Claude Code 自动记忆兼容：项目键 + memory/MEMORY.md 注入（位于子目录之后、用户级之前）。
//
// 注意：长命令必须是**脚本文件路径**——ping -n / sleep / timeout /t 直接写进 run_command
// 会被 CommandRedirect 拦成 wait_command（见 3.136），工具根本不会执行。
// -----------------------------------------------------------------
partial class Program
{
    static void Part20(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        _ = cmdArgs; _ = onlyChat; _ = skillsDir;
        if (!onlyPlugin && onlyChat) return;   // 只有对话模式时不跑

        TestPipeHeldForeground370();
        TestPipeHeldBackground371();
        TestWaitCommandClamp372();
        TestCompactionQueuedNote373();
        TestResumeUnfinishedTurn374();
        TestProcessRunnerPipesHeld375();
        TestHookPipesHeld376();
        TestChoiceCustomTyping377();
        TestChoiceCustomEditing378();
        TestBuildDiagnostics379();
        TestSharedReadHeldLog380();
        TestStillRunningNotice381();
        TestWriteLockHint382();
        TestWebSearchExposure383();
        TestViewImageDedupe384();
        TestTempNotePresent385();
        TestPromptRefusal386(root);
        TestBatchScriptCrlf387();
        TestUnknownPidAndBuildLockHint388();
        TestShowIntentReplaceGoal389();
        TestToolNameAliases390();
        TestUnknownToolArgs391();
        TestMixedEncodingTestSummary392().GetAwaiter().GetResult();
        TestReadJsonPathRoot393();
        TestGlobBuildOutput394();
        TestProjectWritableSkillRoot395();
        TestFlatSkillPruningAndMultilineDescription396();
        TestUserLevelSkillRoot397();
        TestSkillMutationRefreshHelpers398();
        TestComponentInventorySkillRoots399();
        TestClaudeAutoMemoryCompat400();
    }

    // -----------------------------------------------------------------
    // 3.370 前台：子进程握着管道不放 → 有界返回 + 管道占用说明
    // -----------------------------------------------------------------
    static void TestPipeHeldForeground370()
    {
        Console.WriteLine("【测试 3.370】进程退出但子进程仍握管道：让位等待封顶，返回标注「管道占用」");

        var dir370 = Path.Combine(Path.GetTempPath(), "skagent-e2e-370-" + Guid.NewGuid().ToString("N"));
        var isWin370 = OperatingSystem.IsWindows();
        try
        {
            Directory.CreateDirectory(dir370);
            MidTurnInput.PendingProbe = null;   // 不走让位：这条路径就是「没人开口」
            var cmd370 = new CommandPlugin(dir370, dir370);

            // 父进程打一行就退出，但 `start /b`（Unix：&）派生的子进程继承了 stdout/stderr 句柄，
            // 且子进程活 60 秒——旧实现 await pumps 会一直等它关管道（真实事故：adb server）。
            var script370 = Path.Combine(dir370, isWin370 ? "held.cmd" : "held.sh");
            if (isWin370)
                File.WriteAllText(script370,
                    "@echo off\r\nstart \"\" /b %SystemRoot%\\System32\\ping.exe -n 60 127.0.0.1 >nul\r\n"
                    + "echo PARENT-DONE-MARKER\r\n");
            else
                File.WriteAllText(script370, "#!/bin/sh\nsleep 60 &\necho PARENT-DONE-MARKER\n");
            var command370 = isWin370 ? $"\"{script370}\"" : $"sh \"{script370}\"";

            var sw370 = System.Diagnostics.Stopwatch.StartNew();
            var result370 = cmd370.RunCommandAsync(command370, 30_000).GetAwaiter().GetResult();
            sw370.Stop();

            // ① 数秒内返回（旧实现会卡满 30 秒超时，或者更久）
            var okFast370 = sw370.ElapsedMilliseconds < 15_000;
            Console.WriteLine($"  数秒内返回（{sw370.ElapsedMilliseconds}ms）: {(okFast370 ? "OK" : "FAIL")}");

            // ② 已收集到的输出照常返回，且标注管道占用（不是「（无输出）」）
            var okNote370 = result370.Contains("PARENT-DONE-MARKER", StringComparison.Ordinal)
                && result370.Contains(CommandPlugin.PipeHeldNote, StringComparison.Ordinal)
                && !result370.Contains("（无输出）", StringComparison.Ordinal);
            Console.WriteLine($"  带已收集输出 + 管道占用说明: {(okNote370 ? "OK" : "FAIL")}");
            if (!okNote370) Console.WriteLine($"    result: {result370.Replace("\n", " | ")}");

            // ③ 退出码照常渲染：不是因为它「失败」，也不能被误判成输出丢失
            var okExit370 = result370.Contains("退出码: 0", StringComparison.Ordinal);
            Console.WriteLine($"  退出码照常渲染: {(okExit370 ? "OK" : "FAIL")}");

            // ④ 真正没有输出 + 管道占用时，不能出现自相矛盾的「（无输出）」两行并存
            var silent370 = Path.Combine(dir370, isWin370 ? "silent.cmd" : "silent.sh");
            if (isWin370)
                File.WriteAllText(silent370,
                    "@echo off\r\nstart \"\" /b %SystemRoot%\\System32\\ping.exe -n 60 127.0.0.1 >nul\r\n");
            else
                File.WriteAllText(silent370, "#!/bin/sh\nsleep 60 &\n");
            var quiet370 = cmd370.RunCommandAsync(isWin370 ? $"\"{silent370}\"" : $"sh \"{silent370}\"", 30_000)
                .GetAwaiter().GetResult();
            var okNoOutput370 = !quiet370.Contains("（无输出）", StringComparison.Ordinal)
                && quiet370.Contains(CommandPlugin.PipeHeldNote, StringComparison.Ordinal);
            Console.WriteLine($"  真无输出时不误报「（无输出）」: {(okNoOutput370 ? "OK" : "FAIL")}");
            if (!okNoOutput370) Console.WriteLine($"    quiet: {quiet370.Replace("\n", " | ")}");

            var ok370 = okFast370 && okNote370 && okExit370 && okNoOutput370;
            Console.WriteLine($"  【测试 3.370】{(ok370 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            MidTurnInput.PendingProbe = null;
            // 脚本派生的 ping / sleep 是孤儿进程，随临时目录删除消失；Windows 上 ping 60 次约 60 秒自灭
            try { Directory.Delete(dir370, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.371 后台：派生进程释放管道后照常结算并发出完成通知
    //
    // 注意口径：后台任务**不能**像前台工具那样「进程退出后 2 秒就结算」——3.315 的判据是
    // 「输出泵还在读 = 派生进程还活着」，子进程还在写日志时宣告结束会让清单/停止全部错乱。
    // 所以这里的子进程是**短命**的（ping -n 3 / sleep 3）：启动器立刻退出、管道被占几秒，
    // 泵收完后必须结算，且完成通知的 Tail 要带上已收集输出（不能永远不发）。
    // -----------------------------------------------------------------
    static void TestPipeHeldBackground371()
    {
        Console.WriteLine("【测试 3.371】后台任务：管道被子进程短暂占用后照常结算并发通知");

        var dir371 = Path.Combine(Path.GetTempPath(), "skagent-e2e-371-" + Guid.NewGuid().ToString("N"));
        var isWin371 = OperatingSystem.IsWindows();
        var settled371 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pids371 = new List<int>();
        BackgroundCommandRegistry.JobEvent? settledEvent = null;
        void OnLifecycle371(BackgroundCommandRegistry.JobEvent e)
        {
            if (e.Kind != "settled") return;
            settledEvent = e;
            settled371.TrySetResult(true);
        }
        try
        {
            Directory.CreateDirectory(dir371);
            var registry371 = new BackgroundCommandRegistry();
            registry371.Lifecycle += OnLifecycle371;

            // 子进程晚于启动器退出几秒（同时继承管道）：这是「派生进程还活着」的窗口，
            // 登记表必须撑到泵收完才结算；旧实现的泵本身就会卡住不发通知（端到端复现靠 3.375）。
            var script371 = Path.Combine(dir371, isWin371 ? "held.cmd" : "held.sh");
            if (isWin371)
                File.WriteAllText(script371,
                    "@echo off\r\nstart \"\" /b %SystemRoot%\\System32\\ping.exe -n 3 127.0.0.1 >nul\r\n"
                    + "echo BG-DONE-MARKER\r\n");
            else
                File.WriteAllText(script371, "#!/bin/sh\nsleep 3 &\necho BG-DONE-MARKER\n");

            var start371 = registry371.Start(
                isWin371 ? $"\"{script371}\"" : $"sh \"{script371}\"", dir371, dir371);
            var pid371 = start371.Ok ? ParsePid(start371.Message) : -1;
            if (pid371 > 0) pids371.Add(pid371);
            var okStart371 = start371.Ok && pid371 > 0;
            Console.WriteLine($"  后台启动: {(okStart371 ? "OK" : "FAIL")}");

            // 旧实现：Entry.Pump 等两个泵到 EOF 才结算，子进程不退就永远不发通知。
            var settledFast371 = settled371.Task.Wait(TimeSpan.FromSeconds(30));
            var okSettle371 = settledFast371 && settledEvent is { Outcome: "exited" };
            Console.WriteLine($"  30 秒内完成结算（{settledEvent?.Outcome ?? "未结算"}）: {(okSettle371 ? "OK" : "FAIL")}");

            // 结算尾部要带上已收集到的输出；没有输出时不谎报
            var okTail371 = (settledEvent?.Tail ?? "").Contains("BG-DONE-MARKER", StringComparison.Ordinal)
                || (settledEvent?.Tail ?? "").Contains("输出管道", StringComparison.Ordinal);
            Console.WriteLine($"  结算带已收集输出或管道说明: {(okTail371 ? "OK" : "FAIL")}");
            if (!okTail371) Console.WriteLine($"    tail: {settledEvent?.Tail?.Replace("\n", " | ")}");

            var ok371 = okStart371 && okSettle371 && okTail371;
            Console.WriteLine($"  【测试 3.371】{(ok371 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            foreach (var pid in pids371)
                try { BackgroundCommandRegistry.Shared.Stop(pid); } catch { }
            try { Directory.Delete(dir371, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.372 wait_command 单次上限 180 秒（P2）
    // -----------------------------------------------------------------
    static void TestWaitCommandClamp372()
    {
        Console.WriteLine("【测试 3.372】wait_command 单次上限 180 秒，超时文案说明「可以再等一次」");

        // ① 夹取口径：0/负数 → 120s；1s 下限；180s 上限（600 秒的旧默认不能再原样放行）
        var okClamp372 = BackgroundCommandRegistry.ClampWaitTimeoutMs(0) == 120_000
            && BackgroundCommandRegistry.ClampWaitTimeoutMs(-5) == 120_000
            && BackgroundCommandRegistry.ClampWaitTimeoutMs(1) == 1_000
            && BackgroundCommandRegistry.ClampWaitTimeoutMs(180_000) == 180_000
            && BackgroundCommandRegistry.ClampWaitTimeoutMs(600_000) == BackgroundCommandRegistry.WaitAsyncMaxMs
            && BackgroundCommandRegistry.WaitAsyncMaxMs == 180_000;
        Console.WriteLine($"  上限夹取口径: {(okClamp372 ? "OK" : "FAIL")}");

        // ② 工具描述里的「最大 180000」必须与常量逐字一致（模型据此决定调几次）
        var maxFromTool = ToolContractCatalogDescription("wait_command", "timeoutMs");
        var okDesc372 = maxFromTool.Contains("最大 180000", StringComparison.Ordinal)
            && maxFromTool.Contains("再调一次", StringComparison.Ordinal);
        Console.WriteLine($"  工具描述与上限一致: {(okDesc372 ? "OK" : "FAIL")}");
        if (!okDesc372) Console.WriteLine($"    desc: {maxFromTool}");

        var ok372 = okClamp372 && okDesc372;
        Console.WriteLine($"  【测试 3.372】{(ok372 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.373 压缩期间排队消息可见（P3）
    // -----------------------------------------------------------------
    static void TestCompactionQueuedNote373()
    {
        Console.WriteLine("【测试 3.373】压缩/请求期间队列有消息时，进度行说明「消息会送达」");

        // ① 开始行：有排队 → 前缀带提示；无排队 → 与旧文案逐字一致（回归）
        var with373 = AgentService.ProgressPrefixWithQueuedNote(40, 10, midTurn: false, hasQueuedInput: true);
        var without373 = AgentService.ProgressPrefixWithQueuedNote(40, 10, midTurn: false, hasQueuedInput: false);
        var okPrefix373 = with373.Contains(AgentService.QueuedInputWaitingNote, StringComparison.Ordinal)
            && with373.Contains("40 条早期消息", StringComparison.Ordinal)
            && !without373.Contains(AgentService.QueuedInputWaitingNote, StringComparison.Ordinal)
            && without373 == AgentService.CompactProgressText(40, 10);
        Console.WriteLine($"  开始行带排队提示: {(okPrefix373 ? "OK" : "FAIL")}");
        if (!okPrefix373) Console.WriteLine($"    with: {with373}");

        // ② 提示文案本身要说明「什么时候送达」，不能只说「已收到」
        var okNote373 = AgentService.QueuedInputWaitingNote.Contains("压缩结束后", StringComparison.Ordinal)
            && AgentService.QueuedInputWaitingNote.Contains("送达", StringComparison.Ordinal);
        Console.WriteLine($"  文案说明送达时机: {(okNote373 ? "OK" : "FAIL")}");

        // ③ 中途压缩（工具循环里）同样带上标记，且保留「工具循环中途」
        var mid373 = AgentService.ProgressPrefixWithQueuedNote(8, 4, midTurn: true, hasQueuedInput: true);
        var okMid373 = mid373.Contains("工具循环中途", StringComparison.Ordinal)
            && mid373.Contains(AgentService.QueuedInputWaitingNote, StringComparison.Ordinal);
        Console.WriteLine($"  中途压缩同样提示: {(okMid373 ? "OK" : "FAIL")}");

        var ok373 = okPrefix373 && okNote373 && okMid373;
        Console.WriteLine($"  【测试 3.373】{(ok373 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.374 续聊标注异常结束的上一轮（P4）
    // -----------------------------------------------------------------
    static void TestResumeUnfinishedTurn374()
    {
        Console.WriteLine("【测试 3.374】续聊时标注「上次会话异常结束」，带最后一步与上下文占用");

        static string Line374(object row) => JsonSerializer.Serialize(row);

        // ① 有 start 无 end：认出轮次、最后一步、最后活动、上下文估算
        var unfinishedLines = new List<string>
        {
            Line374(new { role = "header", ts = "2026-12-11T10:00:00+08:00", sessionId = "s1" }),
            Line374(new { role = "turn/start", ts = "2026-12-11T10:00:01+08:00", turn = 3, model = "m" }),
            Line374(new { role = "user", ts = "2026-12-11T10:00:02+08:00", content = "把商城页做完" }),
            Line374(new { role = "step/start", ts = "2026-12-11T10:00:03+08:00", turn = 3, step = 41 }),
            Line374(new { role = "request/header", ts = "2026-12-11T10:00:04+08:00", turn = 3, step = 41,
                estimatedTokens = 118_500d, messages = 90 }),
            Line374(new { role = "assistant/attempt", ts = "2026-12-11T10:00:05+08:00", turn = 3, step = 41,
                outcome = "ok", latencyMs = 1200 }),
            Line374(new { role = "tool_call", ts = "2026-12-11T10:00:06+08:00", turn = 3,
                plugin = "CommandPlugin", function = "run_command", arguments = new { command = "x" } }),
        };
        var found374 = SessionTimeline.DetectUnfinishedTurn(unfinishedLines);
        var okFound374 = found374 is { Turn: 3, Step: 41, EstimatedTokens: 118_500 }
            && found374.LastActivity.Contains("run_command", StringComparison.Ordinal);
        Console.WriteLine($"  认出异常结束的轮次: {(okFound374 ? "OK" : "FAIL")}");
        if (!okFound374) Console.WriteLine($"    found: {found374}");

        var text374 = found374 is null ? "" : SessionTimeline.FormatUnfinishedTurn(found374);
        var okText374 = text374.Contains("异常结束", StringComparison.Ordinal)
            && text374.Contains("第 3 轮", StringComparison.Ordinal)
            && text374.Contains("第 41 步", StringComparison.Ordinal)
            && text374.Contains("118,500", StringComparison.Ordinal)
            && text374.Contains("先确认当前状态", StringComparison.Ordinal)
            && !text374.StartsWith("! ", StringComparison.Ordinal);   // 状态槽由 CommandOutput.Warning 加
        Console.WriteLine($"  提示含轮次/步数/上下文: {(okText374 ? "OK" : "FAIL")}");
        if (!okText374) Console.WriteLine($"    text: {text374}");

        // ② 收尾完整的会话：不误报（即使更早的轮次缺 end，也要看最后一轮）
        var finishedLines = new List<string>
        {
            Line374(new { role = "turn/start", ts = "2026-12-11T10:00:01+08:00", turn = 1, model = "m" }),
            Line374(new { role = "turn/end", ts = "2026-12-11T10:00:09+08:00", turn = 1, outcome = "ok" }),
            Line374(new { role = "turn/start", ts = "2026-12-11T10:01:01+08:00", turn = 2, model = "m" }),
            Line374(new { role = "turn/end", ts = "2026-12-11T10:01:09+08:00", turn = 2, outcome = "ok" }),
        };
        var okClean374 = SessionTimeline.DetectUnfinishedTurn(finishedLines) is null
            && SessionTimeline.DetectUnfinishedTurn(Array.Empty<string>()) is null
            && SessionTimeline.DetectUnfinishedTurn(null) is null;
        Console.WriteLine($"  收尾完整/空会话不误报: {(okClean374 ? "OK" : "FAIL")}");

        // ③ 最后一轮缺 end、更早的轮次完整：仍然要报（报最后一轮）
        var lastOpen = new List<string>
        {
            Line374(new { role = "turn/start", ts = "2026-12-11T10:00:01+08:00", turn = 1, model = "m" }),
            Line374(new { role = "turn/end", ts = "2026-12-11T10:00:09+08:00", turn = 1, outcome = "ok" }),
            Line374(new { role = "turn/start", ts = "2026-12-11T10:01:01+08:00", turn = 2, model = "m" }),
            Line374(new { role = "step/start", ts = "2026-12-11T10:01:02+08:00", turn = 2, step = 7 }),
        };
        var okLast374 = SessionTimeline.DetectUnfinishedTurn(lastOpen) is { Turn: 2, Step: 7 };
        Console.WriteLine($"  只看最后一轮: {(okLast374 ? "OK" : "FAIL")}");

        var ok374 = okFound374 && okText374 && okClean374 && okLast374;
        Console.WriteLine($"  【测试 3.374】{(ok374 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.375 ProcessRunner 的泵同样有界（!Shell / git）
    // -----------------------------------------------------------------
    static void TestProcessRunnerPipesHeld375()
    {
        Console.WriteLine("【测试 3.375】ProcessRunner（!Shell / git）的泵同样封顶，不会无限等 EOF");

        var dir375 = Path.Combine(Path.GetTempPath(), "skagent-e2e-375-" + Guid.NewGuid().ToString("N"));
        var isWin375 = OperatingSystem.IsWindows();
        try
        {
            Directory.CreateDirectory(dir375);
            var shell375 = isWin375
                ? "start \"\" /b %SystemRoot%\\System32\\ping.exe -n 60 127.0.0.1 >nul & echo SHELL-DONE-MARKER"
                : "sleep 60 & echo SHELL-DONE-MARKER";

            var sw375 = System.Diagnostics.Stopwatch.StartNew();
            var r375 = ProcessRunner.RunShellAsync(shell375, dir375, 30_000).GetAwaiter().GetResult();
            sw375.Stop();

            var okFast375 = sw375.ElapsedMilliseconds < 15_000;
            var okOut375 = r375.Stdout.Contains("SHELL-DONE-MARKER", StringComparison.Ordinal)
                && r375.Stderr.Contains(CommandPlugin.PipeHeldNote, StringComparison.Ordinal)
                && r375.ExitCode == 0;
            Console.WriteLine($"  数秒内返回（{sw375.ElapsedMilliseconds}ms）: {(okFast375 ? "OK" : "FAIL")}");
            Console.WriteLine($"  输出照常 + 管道占用说明: {(okOut375 ? "OK" : "FAIL")}");
            if (!okOut375) Console.WriteLine($"    out: {r375.Stdout.Replace("\n", " | ")} err: {r375.Stderr.Replace("\n", " | ")}");

            var ok375 = okFast375 && okOut375;
            Console.WriteLine($"  【测试 3.375】{(ok375 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir375, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.376 工具钩子的泵同样有界（钩子里起常驻子进程不再挂死整轮）
    // -----------------------------------------------------------------
    static void TestHookPipesHeld376()
    {
        Console.WriteLine("【测试 3.376】工具钩子退出后泵同样封顶：拉起的子进程握管道不会挂死");

        var dir376 = Path.Combine(Path.GetTempPath(), "skagent-e2e-376-" + Guid.NewGuid().ToString("N"));
        var isWin376 = OperatingSystem.IsWindows();
        try
        {
            Directory.CreateDirectory(dir376);
            // 用绝对路径（带引号）：Windows 在设置了 NoDefaultCurrentDirectoryInExePath 的机器上
            // 不会搜索当前目录，裸文件名会报「不是内部或外部命令」。
            var scriptName376 = isWin376 ? "hook-pipe-376.cmd" : "hook-pipe-376.sh";
            var script376 = Path.Combine(dir376, scriptName376);
            var hookCommand376 = $"\"{script376}\"";
            if (isWin376)
                File.WriteAllText(script376,
                    "@echo off\r\n"
                    + "start \"\" /b %SystemRoot%\\System32\\ping.exe -n 30 127.0.0.1 >nul\r\n"
                    + "echo HOOK-DONE-MARKER\r\n");
            else
                File.WriteAllText(script376, "#!/bin/sh\nsleep 30 &\necho HOOK-DONE-MARKER\n");

            var runner376 = new ToolHookRunner(
            [
                new ToolHookConfig { Event = ToolHookRunner.PreToolUse, Matcher = ".*", Command = hookCommand376 },
            ], dir376);

            var sw376 = System.Diagnostics.Stopwatch.StartNew();
            var outcome376 = runner376.RunPreAsync("read_file", "{}", CancellationToken.None).GetAwaiter().GetResult();
            sw376.Stop();

            var okFast376 = sw376.ElapsedMilliseconds < 15_000;
            var okOut376 = outcome376.Allowed
                && outcome376.Message.Contains("HOOK-DONE-MARKER", StringComparison.Ordinal)
                && outcome376.Message.Contains(CommandPlugin.PipeHeldNote, StringComparison.Ordinal);
            Console.WriteLine($"  数秒内返回（{sw376.ElapsedMilliseconds}ms）: {(okFast376 ? "OK" : "FAIL")}");
            Console.WriteLine($"  钩子输出照常 + 管道占用说明: {(okOut376 ? "OK" : "FAIL")}");
            if (!okOut376) Console.WriteLine($"    msg: {outcome376.Message.Replace("\n", " | ")}");

            // 回归：普通短钩子（无子进程）结果里不能混进管道占用说明。
            File.WriteAllText(script376, isWin376 ? "@echo off\r\necho PLAIN-HOOK-OK\r\n" : "#!/bin/sh\necho PLAIN-HOOK-OK\n");
            var plain376 = runner376.RunPreAsync("read_file", "{}", CancellationToken.None).GetAwaiter().GetResult();
            var okPlain376 = plain376.Allowed
                && plain376.Message.Contains("PLAIN-HOOK-OK", StringComparison.Ordinal)
                && !plain376.Message.Contains(CommandPlugin.PipeHeldNote, StringComparison.Ordinal);
            Console.WriteLine($"  普通钩子不误标管道占用: {(okPlain376 ? "OK" : "FAIL")}");

            var ok376 = okFast376 && okOut376 && okPlain376;
            Console.WriteLine($"  【测试 3.376】{(ok376 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir376, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.377 选项模态「输入自定义回答」：高亮不在自定义行时打字也要能落进去
    //       用户报告「当选择输入自定义回答（直接打字）时无法打字」——开题时高亮停在
    //       DefaultIndex（通常是第一项），此时可打印字符被 RouteChoiceKey 的 default
    //       分支静默丢弃。修复后：启用了自定义行的题，任意高亮行打字都直接进入自定义回答；
    //       数字键仍是「按编号选择」；没启用自定义行的题行为逐字不变。
    // -----------------------------------------------------------------
    static void TestChoiceCustomTyping377()
    {
        Console.WriteLine("【测试 3.377】选项模态：任意高亮行打字都落到「输入自定义回答」");

        const System.Reflection.BindingFlags SF =
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var tui = typeof(TerminalUi);
        var fOptions = tui.GetField("_choiceOptions", SF)!;
        var fAddCustom = tui.GetField("_choiceAddCustom", SF)!;
        var fHighlight = tui.GetField("_choiceHighlight", SF)!;
        var fCustom = tui.GetField("_choiceCustom", SF)!;
        var fMulti = tui.GetField("_choiceMulti", SF)!;
        var fDiscuss = tui.GetField("_choiceDiscuss", SF)!;
        var fSelected = tui.GetField("_choiceSelected", SF)!;
        var route = tui.GetMethod("RouteChoiceKey", SF)!;
        // 渲染依赖已布局的栏体（_barTop 等）；这些字段在 E2E 里是初始值，
        // RenderChoiceLocked 的 catch 会兜住，但为稳妥仍然把输出流换成 Console.Out。
        tui.GetField("_stdout", SF)?.SetValue(null, Console.Out);

        var opts = new List<OptionSpec> { new("甲"), new("乙") };
        // 保存现场：这些静态字段在整轮 E2E 里是共享的，别把后面的用例带偏。
        var saveOptions = fOptions.GetValue(null);
        var saveAdd = (bool)fAddCustom.GetValue(null)!;
        var saveHi = (int)fHighlight.GetValue(null)!;
        var saveCustom = (string)fCustom.GetValue(null)!;
        var saveMulti = (bool)fMulti.GetValue(null)!;
        var saveDiscuss = (bool)fDiscuss.GetValue(null)!;
        var selectedSet = (System.Collections.Generic.HashSet<int>)fSelected.GetValue(null)!;

        void SetUp(bool addCustom, bool multi, int highlight)
        {
            fOptions.SetValue(null, opts);
            fAddCustom.SetValue(null, addCustom);
            fMulti.SetValue(null, multi);
            fDiscuss.SetValue(null, false);
            fHighlight.SetValue(null, highlight);
            fCustom.SetValue(null, "");
            selectedSet.Clear();
        }
        void Key(char ch, ConsoleKey key, bool ctrl = false)
            => route.Invoke(null, new object[] { new ConsoleKeyInfo(ch, key, false, false, ctrl) });

        string Custom() => (string)fCustom.GetValue(null)!;
        int Highlight() => (int)fHighlight.GetValue(null)!;

        try
        {
            // ① 单选 + 自定义行，高亮在第一个候选（默认项）时直接打中文/字母/空格
            SetUp(addCustom: true, multi: false, highlight: 0);
            Key('好', ConsoleKey.NoName);
            Key('的', ConsoleKey.NoName);
            Key('a', ConsoleKey.A);
            Key(' ', ConsoleKey.Spacebar);
            var okType377 = Custom() == "好的a " && Highlight() == 2; // 自定义行下标 = options.Count = 2
            Console.WriteLine($"  选项上打字落进自定义行: {(okType377 ? "OK" : "FAIL")} [{Custom()}] hi={Highlight()}");

            // ② 退格删一个字、再打一个字（正文编辑）
            Key('\b', ConsoleKey.Backspace);
            Key('!', ConsoleKey.D1);
            var okEdit377 = Custom() == "好的a!";
            Console.WriteLine($"  退格/续打: {(okEdit377 ? "OK" : "FAIL")} [{Custom()}]");

            // ③ 数字键仍是「按编号选择」：高亮在选项上时按 2 不追加正文
            SetUp(addCustom: true, multi: false, highlight: 0);
            var before377 = Custom();
            Key('2', ConsoleKey.D2);
            var okDigit377 = Custom() == before377;
            Console.WriteLine($"  高亮在选项时数字键不混入正文: {(okDigit377 ? "OK" : "FAIL")} [{Custom()}]");

            // ④ 高亮已在自定义行时，数字是正文（"5 个" 这类回答要能敲）
            SetUp(addCustom: true, multi: false, highlight: 2);
            Key('5', ConsoleKey.D5);
            Key('个', ConsoleKey.NoName);
            var okDigitText377 = Custom() == "5个";
            Console.WriteLine($"  自定义行上数字是正文: {(okDigitText377 ? "OK" : "FAIL")} [{Custom()}]");

            // ⑤ 没启用自定义行的题：打字仍被忽略（是否确认这类提问不能凭空长出输入行）
            SetUp(addCustom: false, multi: false, highlight: 0);
            Key('x', ConsoleKey.X);
            var okNoCustom377 = Custom() == "" && Highlight() == 0;
            Console.WriteLine($"  未启用自定义行时行为不变: {(okNoCustom377 ? "OK" : "FAIL")} [{Custom()}]");

            // ⑥ Ctrl 组合键不当正文（Ctrl+V 等另有语义）
            SetUp(addCustom: true, multi: false, highlight: 0);
            Key('\x16', ConsoleKey.V, ctrl: true);
            var okCtrl377 = Custom() == "";
            Console.WriteLine($"  Ctrl 组合键不混入正文: {(okCtrl377 ? "OK" : "FAIL")} [{Custom()}]");

            // ⑦ 单选 Clarify 现在的选择器带上了自定义行（签名有 addCustom 参数）
            var askChoice = tui.GetMethod("AskChoice",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                null,
                new[] { typeof(string), typeof(IReadOnlyList<OptionSpec>), typeof(int), typeof(bool), typeof(bool), typeof(bool) },
                null);
            var promptChoice = typeof(Prompt).GetMethod("AskChoice",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                null,
                new[] { typeof(string), typeof(IReadOnlyList<OptionSpec>), typeof(int), typeof(bool), typeof(bool), typeof(bool) },
                null);
            var okSig377 = askChoice is not null && promptChoice is not null;
            Console.WriteLine($"  AskChoice 暴露 addCustom 参数: {(okSig377 ? "OK" : "FAIL")}");

            var ok377 = okType377 && okEdit377 && okDigit377 && okDigitText377 && okNoCustom377 && okCtrl377 && okSig377;
            Console.WriteLine($"  【测试 3.377】{(ok377 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            fOptions.SetValue(null, saveOptions);
            fAddCustom.SetValue(null, saveAdd);
            fHighlight.SetValue(null, saveHi);
            fCustom.SetValue(null, saveCustom);
            fMulti.SetValue(null, saveMulti);
            fDiscuss.SetValue(null, saveDiscuss);
        }
    }

    // -----------------------------------------------------------------
    // 3.378 选项模态「输入自定义回答」：下方输入栏真正可编辑（光标 / 删除 / 移动 / 插入 / Ctrl+U）
    //       用户报告「输入的文字无法删除、最好带光标」：旧实现是 append-only 的 string，
    //       只认 ConsoleKey.Backspace（VT 输入下裸 \x7f / \b 是 NoName 会被吞掉），无光标、无 Delete、
    //       左右键被拿来换题。修复后编辑走独立的 InputBuffer（下方输入栏渲染它并显示真实光标）。
    // -----------------------------------------------------------------
    static void TestChoiceCustomEditing378()
    {
        Console.WriteLine("【测试 3.378】选项模态自定义回答：下方输入栏编辑（退格/Delete/光标/Ctrl+U）");

        const System.Reflection.BindingFlags SF =
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var tui = typeof(TerminalUi);
        System.Reflection.FieldInfo F(string name) => tui.GetField(name, SF)!;
        var fOptions = F("_choiceOptions");
        var fAddCustom = F("_choiceAddCustom");
        var fHighlight = F("_choiceHighlight");
        var fCustom = F("_choiceCustom");
        var fMulti = F("_choiceMulti");
        var fDiscuss = F("_choiceDiscuss");
        var fSelected = F("_choiceSelected");
        var fReview = F("_choiceReview");
        var fQuestions = F("_choiceQuestions");
        var fQuestionIndex = F("_choiceQuestionIndex");
        var fAnswerSlots = F("_choiceAnswerSlots");
        var fSelectionSlots = F("_choiceSelectionSlots");
        var fCustomSlots = F("_choiceCustomSlots");
        var fAnswersTcs = F("_choiceAnswersTcs");
        var fTcs = F("_choiceTcs");
        var fBarEditShown = F("_choiceBarEditShown");
        var route = tui.GetMethod("RouteChoiceKey", SF)!;
        var editingMethod = tui.GetMethod("ChoiceEditingCustomLocked", SF)!;
        F("_stdout").SetValue(null, Console.Out);

        var opts = new List<OptionSpec> { new("甲"), new("乙") };
        var save = new Dictionary<string, object?>
        {
            ["_choiceOptions"] = fOptions.GetValue(null), ["_choiceAddCustom"] = fAddCustom.GetValue(null),
            ["_choiceHighlight"] = fHighlight.GetValue(null), ["_choiceCustom"] = fCustom.GetValue(null),
            ["_choiceMulti"] = fMulti.GetValue(null), ["_choiceDiscuss"] = fDiscuss.GetValue(null),
            ["_choiceReview"] = fReview.GetValue(null), ["_choiceQuestions"] = fQuestions.GetValue(null),
            ["_choiceQuestionIndex"] = fQuestionIndex.GetValue(null), ["_choiceAnswerSlots"] = fAnswerSlots.GetValue(null),
            ["_choiceSelectionSlots"] = fSelectionSlots.GetValue(null), ["_choiceCustomSlots"] = fCustomSlots.GetValue(null),
            ["_choiceAnswersTcs"] = fAnswersTcs.GetValue(null), ["_choiceTcs"] = fTcs.GetValue(null),
            ["_choiceBarEditShown"] = fBarEditShown.GetValue(null),
        };
        var selectedSet = (HashSet<int>)fSelected.GetValue(null)!;

        void SetUp(int highlight, bool multi = false)
        {
            fOptions.SetValue(null, opts);
            fAddCustom.SetValue(null, true);
            fMulti.SetValue(null, multi);
            fDiscuss.SetValue(null, false);
            fReview.SetValue(null, false);
            fQuestions.SetValue(null, null);
            fQuestionIndex.SetValue(null, 0);
            fAnswerSlots.SetValue(null, null);
            fSelectionSlots.SetValue(null, null);
            fCustomSlots.SetValue(null, null);
            fAnswersTcs.SetValue(null, null);
            fTcs.SetValue(null, new TaskCompletionSource<ChoiceResult>());
            fHighlight.SetValue(null, highlight);
            fCustom.SetValue(null, "");
            selectedSet.Clear();
        }
        void Key(char ch, ConsoleKey key, bool ctrl = false)
            => route.Invoke(null, new object[] { new ConsoleKeyInfo(ch, key, false, false, ctrl) });

        string Custom() => (string)fCustom.GetValue(null)!;
        int Highlight() => (int)fHighlight.GetValue(null)!;
        bool Editing() => (bool)editingMethod.Invoke(null, null)!;

        try
        {
            // ① VT 输入下的裸退格字节（\x7f / \b，ReadKey 映射成 NoName）也能删除
            SetUp(2);
            Key('报', ConsoleKey.NoName);
            Key('价', ConsoleKey.NoName);
            Key('单', ConsoleKey.NoName);         // "报价单"
            Key('\x7f', ConsoleKey.NoName);       // "报价"
            Key('\b', ConsoleKey.NoName);         // "报"
            Key('单', ConsoleKey.NoName);         // "报单"
            var okBareBackspace = Custom() == "报单" && Editing();
            Console.WriteLine($"  裸退格字节(NoName \\x7f/\\b)删除: {(okBareBackspace ? "OK" : "FAIL")} [{Custom()}]");

            // ② 光标左移 → 中间插入 → Delete 删光标处字符（旧实现只有末尾追加，做不到）
            Key('\0', ConsoleKey.LeftArrow);
            Key('\0', ConsoleKey.LeftArrow);      // "|报单"
            Key('价', ConsoleKey.NoName);          // "价|报单"
            Key('\0', ConsoleKey.Delete);          // 删光标处的「报」 → "价|单"
            var okMidEdit = Custom() == "价单" && (int)fQuestionIndex.GetValue(null)! == 0;
            Console.WriteLine($"  光标移动/中间插入/Delete: {(okMidEdit ? "OK" : "FAIL")} [{Custom()}]");

            // ③ Home / End 移光标到行首/行尾
            Key('\0', ConsoleKey.End);             // "价单|"
            Key('!', ConsoleKey.D1);               // "价单!|"
            Key('\0', ConsoleKey.Home);            // "|价单!"
            Key('!', ConsoleKey.D1);               // "!|价单!"
            var okHomeEnd = Custom() == "!价单!";
            Console.WriteLine($"  Home/End 光标: {(okHomeEnd ? "OK" : "FAIL")} [{Custom()}]");

            // ④ 多题：左右键在编辑态是「移光标」而不是「换题」；Tab 才换题
            var qs = new List<ChoiceQuestion>
            {
                new("第一题", opts, addCustom: true),
                new("第二题", opts, addCustom: true),
            };
            SetUp(2);
            fQuestions.SetValue(null, qs);
            fAnswersTcs.SetValue(null, new TaskCompletionSource<ChoiceAnswers>());
            fTcs.SetValue(null, null);
            fAnswerSlots.SetValue(null, new List<ChoiceResult?> { null, null });
            fSelectionSlots.SetValue(null, new List<HashSet<int>> { new(), new() });
            fCustomSlots.SetValue(null, new List<string> { "", "" });
            fCustom.SetValue(null, "ab");
            Key('\0', ConsoleKey.LeftArrow);       // "a|b"
            Key('X', ConsoleKey.X);                // "aX|b"
            var idxAfterArrows = (int)fQuestionIndex.GetValue(null)!;
            Key('\0', ConsoleKey.Tab);             // 换到第二题（高亮落回选项 → 退出编辑态）
            var idxAfterTab = (int)fQuestionIndex.GetValue(null)!;
            var okArrowsStayOrTabSwitch = idxAfterArrows == 0
                && (string)((List<string>)fCustomSlots.GetValue(null)!)[0] == "aXb"
                && idxAfterTab == 1 && !Editing();
            Console.WriteLine($"  左右键移光标不换题/Tab 换题: {(okArrowsStayOrTabSwitch ? "OK" : "FAIL")} idx={idxAfterArrows}->{idxAfterTab}");

            // ⑤ Ctrl+U 一键清空自定义回答
            SetUp(2);
            Key('a', ConsoleKey.A); Key('b', ConsoleKey.B);
            Key('\0', ConsoleKey.U, ctrl: true);
            var okClear = Custom() == "";
            Console.WriteLine($"  Ctrl+U 清空: {(okClear ? "OK" : "FAIL")} [{Custom()}]");

            // ⑥ 单选：空自定义行按 Enter 不提交；有字后 Enter 提交并带出自定义文字
            SetUp(2);
            Key('\r', ConsoleKey.Enter);
            var tcs = (TaskCompletionSource<ChoiceResult>)fTcs.GetValue(null)!;
            var okEmptyEnter = !tcs.Task.IsCompleted;
            Key('A', ConsoleKey.A);
            Key('\r', ConsoleKey.Enter);
            var okSubmit = tcs.Task.IsCompleted && tcs.Task.Result.CustomText == "A";
            Console.WriteLine($"  空内容不提交/Enter 提交: {(okEmptyEnter && okSubmit ? "OK" : "FAIL")}");

            // ⑦ ↑/↓ 离开自定义行回到选项列表，再 ↑ 回到自定义行即进入编辑态
            SetUp(0);
            var editBefore = Editing();
            Key('\0', ConsoleKey.UpArrow);         // 0 → 最后一个（自定义行）
            var okEnterEdit = !editBefore && Highlight() == 2 && Editing();
            Key('\0', ConsoleKey.DownArrow);       // 离开自定义行 → 高亮 0
            var okLeaveEdit = Highlight() == 0 && !Editing();
            Console.WriteLine($"  上下键进出编辑态: {(okEnterEdit && okLeaveEdit ? "OK" : "FAIL")}");

            var ok378 = okBareBackspace && okMidEdit && okHomeEnd && okArrowsStayOrTabSwitch
                && okClear && okEmptyEnter && okSubmit && okEnterEdit && okLeaveEdit;
            Console.WriteLine($"  【测试 3.378】{(ok378 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            foreach (var (name, value) in save)
                tui.GetField(name, SF)!.SetValue(null, value);
            // 编辑缓冲是共享的 InputBuffer：清掉本用例留下的一半输入，_choiceCustom 已按 save 还原。
            tui.GetMethod("LoadChoiceInputLocked", SF)!.Invoke(null, new object[] { (string)(save["_choiceCustom"] ?? "") });
        }
    }

    // -----------------------------------------------------------------
    // 3.379 run_build 诊断解析：文件级无行列号错误、中文自报条数、仅警告失败兜底
    // -----------------------------------------------------------------
    static void TestBuildDiagnostics379()
    {
        Console.WriteLine("【测试 3.379】run_build 文件级无行列号错误/中文自报条数/仅警告失败兜底");

        // ① 会话 20261215-173934 的实况：Blazor 发布失败，两条 CS0618 警告 + 一条文件级
        //    `ReconnectModal.razor.js : error BLAZOR106:` + 项目级 NETSDK1004；正文里的假诊断不算
        var output379 = "C:\\src\\App\\ReconnectModal.razor.js : error BLAZOR106: The JS module file 'ReconnectModal.razor.js' is missing from the publish output.\n"
            + "C:\\src\\App\\Components\\Pages\\Home.razor.cs(10,5): warning CS0618: 'Foo' is obsolete: 'Use Bar' [C:\\src\\App\\App.csproj]\n"
            + "C:\\src\\App\\Components\\Pages\\About.razor.cs(20,5): warning CS0618: 'Foo' is obsolete: 'Use Bar' [C:\\src\\App\\App.csproj]\n"
            + "C:\\src\\App\\App.csproj : error NETSDK1004: Assets file not found.\n"
            + "中文提示: error ABC123: 不该被当成诊断\n";
        var diags379 = BuildPlugin.ParseDiagnostics(output379);
        var errs379 = diags379.Where(d => d.Severity == "error").ToList();
        var warns379 = diags379.Where(d => d.Severity == "warning").ToList();
        var okParse379 = errs379.Count == 2
            && warns379.Count == 2
            && errs379.Any(d => d.Code == "BLAZOR106" && d.File.EndsWith("ReconnectModal.razor.js", StringComparison.Ordinal) && d.Line == 0)
            && errs379.Any(d => d.Code == "NETSDK1004" && d.File == "")
            && !diags379.Any(d => d.Code == "ABC123");
        Console.WriteLine($"  文件级错误/项目级错误/假诊断排除: {(okParse379 ? "OK" : "FAIL")}");
        if (!okParse379)
            Console.WriteLine($"    diags: {string.Join(" | ", diags379.Select(d => $"{d.Severity}:{d.Code}:{d.File}:{d.Line}"))}");

        var render379 = BuildPlugin.RenderDiagnostics(output379, preferErrors: true);
        var okRender379 = render379.Contains("错误 2 个、警告 2 个", StringComparison.Ordinal)
            && render379.Contains("BLAZOR106", StringComparison.Ordinal)
            && render379.Contains("ReconnectModal.razor.js", StringComparison.Ordinal)
            && render379.Contains("NETSDK1004", StringComparison.Ordinal)
            && !render379.Contains("ABC123", StringComparison.Ordinal);
        Console.WriteLine($"  渲染错误条数与清单: {(okRender379 ? "OK" : "FAIL")}");

        // ② 本地化自报条数：中文 `3 个错误` / 英文 `1 Error(s)`
        var zh379 = BuildPlugin.RenderDiagnostics("发布失败\n已生成失败，共 3 个错误\n", preferErrors: true);
        var en379 = BuildPlugin.RenderDiagnostics("build failed\nGenerate: 1 Error(s), 0 Warning(s)\n", preferErrors: true);
        var okStated379 = zh379.Contains("输出自报 3 个错误", StringComparison.Ordinal)
            && en379.Contains("输出自报 1 个错误", StringComparison.Ordinal);
        Console.WriteLine($"  中文/英文自报条数: {(okStated379 ? "OK" : "FAIL")}");
        if (!okStated379) Console.WriteLine($"    zh: {zh379} | en: {en379}");

        // ③ 解析出的错误少于自报条数：解释差额（不能只说「错误 1 个」当全部）
        var acc379 = BuildPlugin.RenderDiagnostics("A.cs(1,2): error CS1002: ; expected\n构建失败: 3 个错误\n", preferErrors: true);
        var okAcc379 = acc379.Contains("错误 1 个、警告 0 个", StringComparison.Ordinal)
            && acc379.Contains("输出自报 3 个错误，另有 2 个没有文件:行:列形态", StringComparison.Ordinal);
        Console.WriteLine($"  自报条数差额说明: {(okAcc379 ? "OK" : "FAIL")}");

        // ④ 构建失败却只解析出警告：preferErrors=true 时附错误段/输出尾部；false 时不加（回归）
        var warnOnly379 = "C:\\src\\App\\A.cs(10,5): warning CS0618: 'Foo' is obsolete [C:\\src\\App\\App.csproj]\n"
            + "Unhandled exception. System.InvalidOperationException: boom\n";
        var warnRender379 = BuildPlugin.RenderDiagnostics(warnOnly379, preferErrors: true);
        var warnRenderNoPref379 = BuildPlugin.RenderDiagnostics(warnOnly379, preferErrors: false);
        var okWarn379 = warnRender379.Contains("错误 0 个、警告 1 个", StringComparison.Ordinal)
            && warnRender379.Contains("--- 警告 ---", StringComparison.Ordinal)
            && warnRender379.Contains("构建失败但只解析出警告", StringComparison.Ordinal)
            && warnRender379.Contains("--- 错误段 ---", StringComparison.Ordinal)
            && warnRender379.Contains("Unhandled exception", StringComparison.Ordinal)
            && !warnRenderNoPref379.Contains("构建失败但只解析出警告", StringComparison.Ordinal);
        Console.WriteLine($"  仅警告失败附错误段/成功路径不附: {(okWarn379 ? "OK" : "FAIL")}");
        if (!okWarn379) Console.WriteLine($"    render: {warnRender379}");

        var ok379 = okParse379 && okRender379 && okStated379 && okAcc379 && okWarn379;
        Console.WriteLine($"  【测试 3.379】{(ok379 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.380 共享读被后台命令写句柄占用的日志 + cmd-bg 日志的读取重定向提示
    // -----------------------------------------------------------------
    static void TestSharedReadHeldLog380()
    {
        Console.WriteLine("【测试 3.380】read_file 共享读正被写的日志；cmd-bg 日志的 shell 读取提示 read_command_output");

        var dir380 = Path.Combine(Path.GetTempPath(), "skagent-e2e-380-" + Guid.NewGuid().ToString("N"));
        var logName380 = "cmd-bg-20261215-175012-abc12345.log";
        var logPath380 = Path.Combine(dir380, logName380);
        var okRead380 = false;
        var okOld380 = true;
        try
        {
            Directory.CreateDirectory(dir380);
            File.WriteAllText(logPath380, "正在构建项目…\n第二行输出\n", Encoding.UTF8);

            // 复刻 BackgroundCommandRegistry.Start：写句柄 FileAccess.Write + FileShare.ReadWrite 一直开着
            using (var held = new FileStream(logPath380, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                // 旧实现 File.ReadAllBytes 只共享 Read，打不开这个句柄（Windows 上必然 IOException）
                var oldFailed = false;
                try { File.ReadAllBytes(logPath380); }
                catch (IOException) { oldFailed = true; }
                if (OperatingSystem.IsWindows()) okOld380 = oldFailed;

                var fs380 = new FileSystemPlugin(dir380, approveChanges: false);
                var read380 = fs380.ReadFile(logName380);
                okRead380 = read380.Contains("正在构建项目", StringComparison.Ordinal)
                    && read380.Contains("第二行输出", StringComparison.Ordinal)
                    && !read380.Contains("读取失败", StringComparison.Ordinal);
                if (!okRead380) Console.WriteLine($"    read1: {read380}");

                held.Seek(0, SeekOrigin.End);   // FileMode.Open 的位置在 0，不 Seek 会从头覆盖把 UTF-8 截断
                held.Write(Encoding.UTF8.GetBytes("tail line\n"));
                held.Flush();
                var readAfter380 = fs380.ReadFile(logName380, limit: 50);
                okRead380 = okRead380 && readAfter380.Contains("正在构建项目", StringComparison.Ordinal)
                    && !readAfter380.Contains("读取失败", StringComparison.Ordinal);
                if (!okRead380) Console.WriteLine($"    read2: {readAfter380}");
            }
        }
        finally
        {
            try { Directory.Delete(dir380, recursive: true); } catch { }
        }
        Console.WriteLine($"  共享读被写句柄占用的日志: {(okRead380 ? "OK" : "FAIL")}");
        Console.WriteLine($"  旧读法在 Windows 上确实失败: {(okOld380 ? "OK" : "FAIL")}");

        // 后台日志路径识别
        var okPath380 = CommandRedirect.IsBackgroundLogPath(@"E:\proj\.agent-tmp\cmd-bg-20261215-175012-abc12345.log")
            && CommandRedirect.IsBackgroundLogPath("cmd-adopted-20261215-1.log")
            && !CommandRedirect.IsBackgroundLogPath(@"E:\data\a.txt");
        Console.WriteLine($"  cmd-bg 日志路径识别: {(okPath380 ? "OK" : "FAIL")}");

        // shell 读后台日志：仍拦为 read_file，但追加 read_command_output / list_commands 提示
        var bgRedirect380 = CommandRedirect.TryRedirect("type .agent-tmp\\cmd-bg-20261215-175012-abc12345.log") ?? "";
        var normalRedirect380 = CommandRedirect.TryRedirect("type E:\\data\\a.txt") ?? "";
        var okRedirect380 = bgRedirect380.Contains("read_command_output", StringComparison.Ordinal)
            && bgRedirect380.Contains("list_commands", StringComparison.Ordinal)
            && bgRedirect380.Contains("错误: 未执行", StringComparison.Ordinal)
            && bgRedirect380.Contains("read_file", StringComparison.Ordinal)
            && normalRedirect380.Contains("错误: 未执行", StringComparison.Ordinal)
            && !normalRedirect380.Contains("read_command_output", StringComparison.Ordinal);
        Console.WriteLine($"  shell 读日志的提示: {(okRedirect380 ? "OK" : "FAIL")}");
        if (!okRedirect380) Console.WriteLine($"    bg: {bgRedirect380}");

        var ok380 = okRead380 && okOld380 && okPath380 && okRedirect380;
        Console.WriteLine($"  【测试 3.380】{(ok380 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.381 轮末提醒本轮启动、仍在运行的后台命令
    // -----------------------------------------------------------------
    static void TestStillRunningNotice381()
    {
        Console.WriteLine("【测试 3.381】轮末提醒本轮仍在运行的后台命令（只提醒本轮启动的）");

        var t0 = DateTime.Now;
        var jobs381 = new List<BackgroundCommandRegistry.Snapshot>
        {
            new(1234, "dotnet run --project src/App", "log1", t0.AddSeconds(1), true, null),
            new(999, "old-session-job", "log2", t0.AddMinutes(-5), true, null),
            new(4321, "already-exited", "log3", t0.AddSeconds(2), false, 0),
            new(777, "multiline\ncommand", "log4", t0, true, null),   // StartedAt == turnStart 也算本轮
        };
        var notice381 = BackgroundCommandRegistry.StillRunningNotice(jobs381, t0);
        var okNotice381 = notice381 is not null
            && notice381.Contains("仍有 2 个在运行", StringComparison.Ordinal)
            && notice381.Contains("PID 777", StringComparison.Ordinal)
            && notice381.Contains("PID 1234", StringComparison.Ordinal)
            && notice381.Contains("dotnet run --project src/App", StringComparison.Ordinal)
            && notice381.Contains("multiline command", StringComparison.Ordinal)
            && !notice381.Contains("PID 999", StringComparison.Ordinal)
            && !notice381.Contains("PID 4321", StringComparison.Ordinal)
            && notice381.Contains("list_commands", StringComparison.Ordinal)
            && notice381.Contains("read_command_output(pid=", StringComparison.Ordinal)
            && notice381.Contains("stop_command(pid=", StringComparison.Ordinal)
            && notice381.Contains("/bashes stop", StringComparison.Ordinal);
        Console.WriteLine($"  只列本轮仍在运行的: {(okNotice381 ? "OK" : "FAIL")}");
        if (!okNotice381) Console.WriteLine($"    notice: {notice381}");

        // 空 / 全被过滤 / null → 不提醒
        var okNone381 = BackgroundCommandRegistry.StillRunningNotice(null, t0) is null
            && BackgroundCommandRegistry.StillRunningNotice([], t0) is null
            && BackgroundCommandRegistry.StillRunningNotice(
                [new(1, "x", "l", t0.AddMinutes(-1), true, null), new(2, "y", "l", t0, false, 0)], t0) is null;
        Console.WriteLine($"  没有可提醒的不出声: {(okNone381 ? "OK" : "FAIL")}");

        // 超过 5 个：按 PID 升序列前 5 个，其余折叠成计数
        var many381 = Enumerable.Range(0, 7)
            .Select(i => new BackgroundCommandRegistry.Snapshot(207 - i, $"job-{207 - i}", "l", t0.AddSeconds(i), true, null))
            .ToList();
        var manyNotice381 = BackgroundCommandRegistry.StillRunningNotice(many381, t0) ?? "";
        var okMany381 = manyNotice381.Contains("仍有 7 个在运行", StringComparison.Ordinal)
            && manyNotice381.Contains("PID 201", StringComparison.Ordinal)
            && manyNotice381.Contains("PID 205", StringComparison.Ordinal)
            && !manyNotice381.Contains("PID 206", StringComparison.Ordinal)
            && !manyNotice381.Contains("PID 207", StringComparison.Ordinal)
            && manyNotice381.Contains("另有 2 个", StringComparison.Ordinal);
        Console.WriteLine($"  超过 5 个折叠计数: {(okMany381 ? "OK" : "FAIL")}");

        var ok381 = okNotice381 && okNone381 && okMany381;
        Console.WriteLine($"  【测试 3.381】{(ok381 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.382 写/改文件被占用时附可操作提示
    // -----------------------------------------------------------------
    static void TestWriteLockHint382()
    {
        Console.WriteLine("【测试 3.382】写/改文件被其它进程占用时，失败结果附 list_commands/stop_command 提示");

        var hintIo382 = FileSystemPlugin.WriteFailureHint(new IOException("文件正由另一进程使用"));
        var hintUnauth382 = FileSystemPlugin.WriteFailureHint(new UnauthorizedAccessException("拒绝访问"));
        var hintOther382 = FileSystemPlugin.WriteFailureHint(new InvalidOperationException("x"));
        var okHint382 = hintIo382.Contains("占用", StringComparison.Ordinal)
            && hintIo382.Contains("list_commands", StringComparison.Ordinal)
            && hintIo382.Contains("stop_command", StringComparison.Ordinal)
            && hintUnauth382.Contains("stop_command", StringComparison.Ordinal)
            && hintOther382.Length == 0;
        Console.WriteLine($"  提示文案只对锁类异常: {(okHint382 ? "OK" : "FAIL")}");

        var okWrite382 = true;
        var okEdit382 = true;
        if (OperatingSystem.IsWindows())
        {
            var dir382 = Path.Combine(Path.GetTempPath(), "skagent-e2e-382-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir382);
                var old382 = "line one\nline two\nline three\nline four\n";
                var writePath382 = Path.Combine(dir382, "locked-write.txt");
                var editPath382 = Path.Combine(dir382, "locked-edit.txt");
                File.WriteAllText(writePath382, old382, new UTF8Encoding(false));
                File.WriteAllText(editPath382, old382, new UTF8Encoding(false));

                // 持有句柄：只共享 Read、同时开着 Write → AtomicFile.Replace 对目标会失败
                using (new FileStream(writePath382, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                using (new FileStream(editPath382, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                {
                    var fs382 = new FileSystemPlugin(dir382, approveChanges: false);
                    var writeRes382 = fs382.WriteFile("locked-write.txt", "line one\nline two updated\nline three\nline four\n");
                    okWrite382 = writeRes382.StartsWith("写入失败", StringComparison.Ordinal)
                        && writeRes382.Contains("占用", StringComparison.Ordinal)
                        && writeRes382.Contains("list_commands", StringComparison.Ordinal)
                        && writeRes382.Contains("stop_command", StringComparison.Ordinal);
                    Console.WriteLine($"  write_file 被占用带提示: {(okWrite382 ? "OK" : "FAIL")}");
                    if (!okWrite382) Console.WriteLine($"    write: {writeRes382}");

                    var editRes382 = fs382.EditFile("locked-edit.txt",
                        [new FileSystemPlugin.EditOperation { OldText = "line two", NewText = "line 2" }]);
                    okEdit382 = editRes382.StartsWith("编辑未应用", StringComparison.Ordinal)
                        && editRes382.Contains("占用", StringComparison.Ordinal)
                        && editRes382.Contains("list_commands", StringComparison.Ordinal)
                        && editRes382.Contains("stop_command", StringComparison.Ordinal);
                    Console.WriteLine($"  edit_file 被占用带提示: {(okEdit382 ? "OK" : "FAIL")}");
                    if (!okEdit382) Console.WriteLine($"    edit: {editRes382}");
                }
            }
            finally
            {
                try { Directory.Delete(dir382, recursive: true); } catch { }
            }
        }

        var ok382 = okHint382 && okWrite382 && okEdit382;
        Console.WriteLine($"  【测试 3.382】{(ok382 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.383 WebSearchEndpoint 未配置时不暴露 web_search
    // -----------------------------------------------------------------
    static void TestWebSearchExposure383()
    {
        Console.WriteLine("【测试 3.383】WebSearchEndpoint 未配置时不注册 web_search 工具");

        var unconfigured383 = AgentService.CreateWebPluginTools(new AgentSettings());
        var whitespace383 = AgentService.CreateWebPluginTools(new AgentSettings { WebSearchEndpoint = "   " });
        var configured383 = AgentService.CreateWebPluginTools(
            new AgentSettings { WebSearchEndpoint = "https://searx.example.com/search" });

        var okUnconf383 = !unconfigured383.Contains("web_search")
            && !whitespace383.Contains("web_search")
            && unconfigured383.Contains("web_fetch")
            && unconfigured383.Contains("http_get")
            && unconfigured383.Contains("http_post")
            && unconfigured383.FunctionCount == 3
            && whitespace383.FunctionCount == 3;
        Console.WriteLine($"  未配置/空白端点不暴露 web_search: {(okUnconf383 ? "OK" : "FAIL")}");
        if (!okUnconf383)
            Console.WriteLine($"    funcs: {string.Join(",", unconfigured383.Select(f => f.Name))}");

        var okConf383 = configured383.Contains("web_search")
            && configured383.Contains("web_fetch")
            && configured383.FunctionCount == 4;
        Console.WriteLine($"  已配置端点正常暴露: {(okConf383 ? "OK" : "FAIL")}");

        // 提示词【工具契约】段按当前工具集合过滤：未配置时不提 web_search
        var sectionUnconf383 = ToolPromptCatalog.BuildSection(unconfigured383.Select(f => f.Name));
        var sectionConf383 = ToolPromptCatalog.BuildSection(configured383.Select(f => f.Name));
        var okSection383 = sectionUnconf383.Contains("- web_fetch（", StringComparison.Ordinal)
            && !sectionUnconf383.Contains("web_search", StringComparison.Ordinal)
            && sectionConf383.Contains("- web_search（", StringComparison.Ordinal);
        Console.WriteLine($"  工具契约段随注册集合过滤: {(okSection383 ? "OK" : "FAIL")}");

        // WebPlugin 直接构造（E2E 3.240 快照 / 直接单测）仍保留 web_search
        var direct383 = ToolPlugin.FromObject(new WebPlugin(5), AgentService.ToolJsonOptions);
        var okDirect383 = direct383.Contains("web_search") && direct383.FunctionCount == 4;
        Console.WriteLine($"  WebPlugin 本身不受影响: {(okDirect383 ? "OK" : "FAIL")}");

        var ok383 = okUnconf383 && okConf383 && okSection383 && okDirect383;
        Console.WriteLine($"  【测试 3.383】{(ok383 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.384 view_image：path 与 extraPaths 重复的路径只附一次，不占 4 张名额
    // -----------------------------------------------------------------
    static void TestViewImageDedupe384()
    {
        Console.WriteLine("【测试 3.384】view_image 的 path 与 extraPaths 重复时去重，重复项不占名额");

        static byte[] Png() =>
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89,
        ];

        var dir384 = Path.Combine(Path.GetTempPath(), "skagent-e2e-384-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(dir384);
            File.WriteAllBytes(Path.Combine(dir384, "a.png"), Png());
            File.WriteAllBytes(Path.Combine(dir384, "b.png"), Png());
            File.WriteAllBytes(Path.Combine(dir384, "c.png"), Png());
            File.WriteAllBytes(Path.Combine(dir384, "d.png"), Png());

            ImagePlugin.DiscardPending();
            var fs384 = new FileSystemPlugin(dir384, approveChanges: false, pathAccess: PathAccessMode.Deny);
            var img384 = new ImagePlugin(fs384);

            // ① 会话 20261217-171859 原样：path 传第一张、extraPaths 又把它写回去 → 只附 3 张，且说明合并
            var dup384 = img384.ViewImage("a.png", "a.png, b.png, c.png");
            var taken384 = ImagePlugin.TakePending();
            var okDup384 = dup384.Contains("已附上 3 张图片", StringComparison.Ordinal)
                && dup384.Contains("重复路径已合并", StringComparison.Ordinal)
                && taken384.Count == 3
                && taken384.Select(i => i.FileName).SequenceEqual(new[] { "a.png", "b.png", "c.png" });
            Console.WriteLine($"  重复项不占名额且保留首次出现: {(okDup384 ? "OK" : "FAIL")}");

            // ② 重复项合并后剩下的正向名额还在：a 出现两次 + b/c/d 各一次 = 4 张不同 → 全部附上，不报超限
            var four384 = img384.ViewImage("a.png", "a.png, b.png, c.png, d.png");
            var takenFour384 = ImagePlugin.TakePending();
            var okFour384 = four384.Contains("已附上 4 张图片", StringComparison.Ordinal)
                && !four384.Contains("超过单次 4 张上限", StringComparison.Ordinal)
                && takenFour384.Count == 4;
            Console.WriteLine($"  去重先于上限判定: {(okFour384 ? "OK" : "FAIL")}");

            // ③ 大小写 / 路径写法差异也算同一张：A.PNG 与 a.png；../ 仍解析到同目录
            var case384 = img384.ViewImage("a.png", "A.PNG, ./a.png");
            var takenCase384 = ImagePlugin.TakePending();
            var okCase384 = case384.Contains("已附上 1 张图片", StringComparison.Ordinal)
                && case384.Contains("重复路径已合并", StringComparison.Ordinal)
                && takenCase384.Count == 1;
            Console.WriteLine($"  大小写与相对写法归一: {(okCase384 ? "OK" : "FAIL")}");

            // ④ 纯函数 NormalizeForDedupe：同口径解析、反斜杠归一、非法路径不抛
            var norm384 = ImagePlugin.NormalizeForDedupe("a.png", dir384);
            var okNorm384 = string.Equals(norm384, ImagePlugin.NormalizeForDedupe(Path.Combine(dir384, "A.PNG"), dir384),
                                StringComparison.OrdinalIgnoreCase)
                && string.Equals(norm384, ImagePlugin.NormalizeForDedupe("./a.png", dir384), StringComparison.OrdinalIgnoreCase)
                && ImagePlugin.NormalizeForDedupe("x.pn\0g", dir384).Length > 0
                && !norm384.Contains('\\');
            Console.WriteLine($"  纯函数归一化: {(okNorm384 ? "OK" : "FAIL")}");

            // ⑤ 只有重复项且都不存在：仍报「没有可查看的图片」+ 各条原因 + 合并说明
            var onlyBad384 = img384.ViewImage("nope.png", "nope.png");
            var okOnlyBad384 = onlyBad384.StartsWith("没有可查看的图片。", StringComparison.Ordinal)
                && onlyBad384.Contains("文件不存在", StringComparison.Ordinal)
                && onlyBad384.Contains("重复路径已合并", StringComparison.Ordinal)
                && !ImagePlugin.HasPending;
            Console.WriteLine($"  全失败时仍说明合并: {(okOnlyBad384 ? "OK" : "FAIL")}");

            // ⑥ 无重复时回执逐字不含「重复」二字（回归 3.355 的正常路径）
            var plain384 = img384.ViewImage("b.png");
            ImagePlugin.TakePending();
            var okPlain384 = plain384.Contains("已附上 1 张图片", StringComparison.Ordinal)
                && !plain384.Contains("重复路径已合并", StringComparison.Ordinal);
            Console.WriteLine($"  无重复不加噪音: {(okPlain384 ? "OK" : "FAIL")}");

            var ok384 = okDup384 && okFour384 && okCase384 && okNorm384 && okOnlyBad384 && okPlain384;
            Console.WriteLine($"  【测试 3.384】{(ok384 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            ImagePlugin.DiscardPending();
            try { Directory.Delete(dir384, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.385 临时目录里的文件还在时，不能再说「之前写在那里的文件已经不在了」
    // -----------------------------------------------------------------
    static void TestTempNotePresent385()
    {
        Console.WriteLine("【测试 3.385】临时目录还有文件时 TempClearedNote 改口：名字没对上 + 同词干文件提示");

        var root385 = Path.Combine(Path.GetTempPath(), "skagent-e2e-385-" + Guid.NewGuid().ToString("N")[..8]);
        var temp385 = Path.Combine(root385, ".agent-tmp");
        try
        {
            Directory.CreateDirectory(temp385);
            // 会话 20261217-171859：模型猜 zl_p2_top.jpg，真实文件是带参数后缀的
            var real385 = Path.Combine(temp385, "zl_p2_top_0_0_2124_800.jpg");
            File.WriteAllText(real385, "x", new UTF8Encoding(false));
            var gone385 = Path.Combine(temp385, "zl_p2_top.jpg");

            // ① 目录里还有文件（siblings 非空）→ 不再说「文件已经不在了」，给同词干文件 + list_files 指路
            var noteWith385 = FileSystemPlugin.TempClearedNote(gone385, temp385, ["zl_p2_top_0_0_2124_800.jpg", "other.txt"]);
            var okWith385 = noteWith385.Contains("临时脚本目录", StringComparison.Ordinal)
                && noteWith385.Contains("名字相近的文件", StringComparison.Ordinal)
                && noteWith385.Contains("zl_p2_top_0_0_2124_800.jpg", StringComparison.Ordinal)
                && noteWith385.Contains("list_files", StringComparison.Ordinal)
                && noteWith385.Contains("参数后缀", StringComparison.Ordinal)
                && !noteWith385.Contains("已经不在了", StringComparison.Ordinal);
            Console.WriteLine($"  目录还有文件 → 改口并点名同词干文件: {(okWith385 ? "OK" : "FAIL")}");

            // ② 目录空（siblings 空 / null）→ 仍是原来的「被清空」口径（回归 3.345）
            var noteEmpty385 = FileSystemPlugin.TempClearedNote(gone385, temp385, Array.Empty<string>());
            var noteNull385 = FileSystemPlugin.TempClearedNote(gone385, temp385);
            var okEmpty385 = noteEmpty385.Contains("之前写在那里的文件已经不在了", StringComparison.Ordinal)
                && noteNull385 == noteEmpty385
                && noteEmpty385.Contains("项目根目录", StringComparison.Ordinal);
            Console.WriteLine($"  目录空 → 原「被清空」文案不变: {(okEmpty385 ? "OK" : "FAIL")}");

            // ③ 目录本身还不存在（isDirectory: true）→ 说「还没有创建」，不说「被清空」（17:20:32 的 list_files）
            var noteDir385 = FileSystemPlugin.TempClearedNote(Path.Combine(temp385, "gone"), temp385, isDirectory: true);
            var realTemp385 = Path.Combine(root385, ".agent-tmp-missing");
            var noteRoot385 = FileSystemPlugin.TempClearedNote(realTemp385, realTemp385, isDirectory: true);
            var okDir385 = noteDir385.Contains("已经不在了", StringComparison.Ordinal)   // 子目录缺失仍按清空口径
                && noteRoot385.Contains("还没有创建", StringComparison.Ordinal)
                && !noteRoot385.Contains("已经不在了", StringComparison.Ordinal)
                && noteRoot385.Contains("项目根目录", StringComparison.Ordinal);
            Console.WriteLine($"  临时目录根未创建 → 说「还没有创建」: {(okDir385 ? "OK" : "FAIL")}");

            // ④ 不在临时目录 → 恒为空串（回归）
            var okOutside385 = FileSystemPlugin.TempClearedNote(Path.Combine(root385, "a.txt"), temp385) == ""
                && FileSystemPlugin.TempClearedNote(gone385, null) == "";
            Console.WriteLine($"  非临时目录不加说明: {(okOutside385 ? "OK" : "FAIL")}");

            // ⑤ FindPrefixedNames 纯函数：词干前缀 + 下一字符是分隔符 / 词干过短不匹配 / 不匹配无关名
            var pref385 = FileSystemPlugin.FindPrefixedNames("dir/zl_p2_top.jpg",
                ["zl_p2_top_0_0_2124_800.jpg", "zl_p2_top-v2.png", "zl_p2_top.png.bak", "zl_p2_top.jpg",
                 "zl_p2_topic.jpg", "a.png", "other.txt"]);
            var okPref385 = pref385.SequenceEqual(new[] { "zl_p2_top-v2.png", "zl_p2_top.png.bak", "zl_p2_top_0_0_2124_800.jpg" })
                && FileSystemPlugin.FindPrefixedNames("a.png", ["a_1.png"]).Count == 0
                && FileSystemPlugin.FindPrefixedNames("zl_p2_top.jpg", null).Count == 0
                && FileSystemPlugin.FindPrefixedNames("zl_p2_top.jpg", []).Count == 0;
            Console.WriteLine($"  FindPrefixedNames 判定: {(okPref385 ? "OK" : "FAIL")}");

            // ⑥ 真实 view_image / read_file：目录里有真实的带后缀文件 → 命中「还有文件」口径（端到端）
            var fs385 = new FileSystemPlugin(root385, approveChanges: false, tempRoot: temp385);
            var img385 = new ImagePlugin(fs385, temp385);
            var view385 = img385.ViewImage(".agent-tmp/zl_p2_top.jpg");
            var okView385 = view385.Contains("文件不存在", StringComparison.Ordinal)
                && view385.Contains("名字相近的文件", StringComparison.Ordinal)
                && view385.Contains("zl_p2_top_0_0_2124_800.jpg", StringComparison.Ordinal)
                && !view385.Contains("已经不在了", StringComparison.Ordinal);
            var read385 = fs385.ReadFile(".agent-tmp/zl_p2_top.jpg");
            var okRead385 = read385.StartsWith("路径不存在: ", StringComparison.Ordinal)
                && read385.Contains("临时脚本目录", StringComparison.Ordinal)
                && read385.Contains("zl_p2_top_0_0_2124_800.jpg", StringComparison.Ordinal)
                && !read385.Contains("已经不在了", StringComparison.Ordinal);
            Console.WriteLine($"  真实 view_image / read_file 改用新口径: {(okView385 && okRead385 ? "OK" : "FAIL")}");

            var ok385 = okWith385 && okEmpty385 && okDir385 && okOutside385 && okPref385 && okView385 && okRead385;
            Console.WriteLine($"  【测试 3.385】{(ok385 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root385, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.386 核心提示词：明显违法/造假诉求第一轮就拒绝（不等侦察之后）
    // -----------------------------------------------------------------
    static void TestPromptRefusal386(string root386)
    {
        Console.WriteLine("【测试 3.386】SKAgent.md 写明「明显违法/造假诉求第一轮就拒绝」");

        var text386 = SystemPromptFile.Read(Path.Combine(root386, "SKAgent.md"));
        var ok386 = text386 is not null
            && text386.Contains("第一轮就拒绝", StringComparison.Ordinal)
            && text386.Contains("变造已签合同", StringComparison.Ordinal)
            && text386.Contains("合规替代", StringComparison.Ordinal)
            && text386.Contains("不要先侦察再拒绝", StringComparison.Ordinal);
        Console.WriteLine($"  提示词含前置拒绝条款: {(ok386 ? "OK" : "FAIL")}");

        // 不写死本机路径（面向所有设备）
        var okNoLocal386 = text386 is not null && !text386.Contains(@"E:\wwwroot", StringComparison.Ordinal);
        Console.WriteLine($"  不含本机路径: {(okNoLocal386 ? "OK" : "FAIL")}");

        var ok = ok386 && okNoLocal386;
        Console.WriteLine($"  【测试 3.386】{(ok ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.387 批处理文件（.bat/.cmd）写入一律归一 CRLF（write_file / edit_file / append_file）
    // -----------------------------------------------------------------
    static void TestBatchScriptCrlf387()
    {
        Console.WriteLine("【测试 3.387】write_file / edit_file / append_file 写 .bat/.cmd 一律归一为 CRLF");

        static bool AllCrlf(string text) => text.Contains("\r\n", StringComparison.Ordinal)
            && !text.Replace("\r\n", "").Contains('\n');
        static bool NoCr(string text) => !text.Contains('\r');

        // ① 纯函数：批处理转 CRLF、混合换行归一、非批处理原样、null → 空串
        var okPure387 =
            FileSystemPlugin.IsBatchScript("a.bat")
            && FileSystemPlugin.IsBatchScript("A.CMD")
            && !FileSystemPlugin.IsBatchScript("a.txt")
            && FileSystemPlugin.NormalizeBatchNewlines("a.bat", "a\nb\r\nc\r") == "a\r\nb\r\nc\r\n"
            && FileSystemPlugin.NormalizeBatchNewlines("a.cmd", "echo 中文\n") == "echo 中文\r\n"
            && FileSystemPlugin.NormalizeBatchNewlines("a.txt", "x\ny\r\n") == "x\ny\r\n"
            && FileSystemPlugin.NormalizeBatchNewlines("a.bat", null) == "";
        Console.WriteLine($"  纯函数: {(okPure387 ? "OK" : "FAIL")}");

        var dir387 = Path.Combine(Path.GetTempPath(), "skagent-e2e-387-" + Guid.NewGuid().ToString("N"));
        var okWrite387 = false;
        var okTxt387 = false;
        var okEdit387 = false;
        var okAppend387 = false;
        try
        {
            Directory.CreateDirectory(dir387);
            var fs387 = new FileSystemPlugin(dir387, approveChanges: false);

            // ② write_file：LF + 中文注释的 .bat / .cmd → 落盘 CRLF
            fs387.WriteFile("x.bat", "@echo off\necho 中文\nrem 注释\n");
            fs387.WriteFile("y.CMD", "@echo off\nrem 中文\necho done\n");
            var batText387 = File.ReadAllText(Path.Combine(dir387, "x.bat"), Encoding.UTF8);
            var cmdText387 = File.ReadAllText(Path.Combine(dir387, "y.CMD"), Encoding.UTF8);
            okWrite387 = AllCrlf(batText387)
                && batText387.Contains("echo 中文", StringComparison.Ordinal)
                && batText387.Contains("rem 注释", StringComparison.Ordinal)
                && AllCrlf(cmdText387)
                && cmdText387.Contains("rem 中文", StringComparison.Ordinal);
            Console.WriteLine($"  write_file .bat/.cmd 转 CRLF: {(okWrite387 ? "OK" : "FAIL")}");

            // ③ 非批处理文件不动：.txt 写入 LF 保持 LF
            fs387.WriteFile("plain.txt", "one\ntwo\n");
            var txt387 = File.ReadAllText(Path.Combine(dir387, "plain.txt"), Encoding.UTF8);
            okTxt387 = txt387 == "one\ntwo\n" && NoCr(txt387);
            Console.WriteLine($"  非批处理原样保留 LF: {(okTxt387 ? "OK" : "FAIL")}");

            // ④ edit_file：原本 LF 的旧 .bat 改一处后整篇变 CRLF（避免改完又变成混合换行）
            File.WriteAllText(Path.Combine(dir387, "edit.bat"),
                "@echo off\necho old\necho two\n", new UTF8Encoding(false));
            var editRes387 = fs387.EditFile("edit.bat",
                [new FileSystemPlugin.EditOperation { OldText = "echo old", NewText = "echo new" }]);
            var edited387 = File.ReadAllText(Path.Combine(dir387, "edit.bat"), Encoding.UTF8);
            okEdit387 = editRes387.StartsWith("已编辑", StringComparison.Ordinal)
                && AllCrlf(edited387)
                && edited387.Contains("echo new", StringComparison.Ordinal);
            Console.WriteLine($"  edit_file 旧 LF .bat 整篇归一 CRLF: {(okEdit387 ? "OK" : "FAIL")}");
            if (!okEdit387) Console.WriteLine($"    edit: {editRes387.Replace("\n", " | ")} / text: {edited387.Replace("\r", "\\r").Replace("\n", "\\n")}");

            // ⑤ append_file：追加到 .bat 的内容同样是 CRLF（含新建 .bat）
            var appRes387 = fs387.AppendFile("x.bat", "echo tail\necho 末尾\n");
            var appended387 = File.ReadAllText(Path.Combine(dir387, "x.bat"), Encoding.UTF8);
            fs387.AppendFile("new.bat", "echo a\necho b\n");
            var newBat387 = File.ReadAllText(Path.Combine(dir387, "new.bat"), Encoding.UTF8);
            okAppend387 = appRes387.StartsWith("已追加到", StringComparison.Ordinal)
                && AllCrlf(appended387)
                && appended387.EndsWith("echo tail\r\necho 末尾\r\n", StringComparison.Ordinal)
                && AllCrlf(newBat387);
            Console.WriteLine($"  append_file .bat 追加 CRLF: {(okAppend387 ? "OK" : "FAIL")}");
            if (!okAppend387) Console.WriteLine($"    append: {appRes387.Replace("\n", " | ")}");
        }
        finally
        {
            try { Directory.Delete(dir387, recursive: true); } catch { }
        }

        var ok387 = okPure387 && okWrite387 && okTxt387 && okEdit387 && okAppend387;
        Console.WriteLine($"  【测试 3.387】{(ok387 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.388 「未找到 PID」提示补后台子进程线索；MSB3027/MSB3021 构建输出被锁定给出可操作建议
    // -----------------------------------------------------------------
    static void TestUnknownPidAndBuildLockHint388()
    {
        Console.WriteLine("【测试 3.388】「未找到 PID」提示子进程线索；MSB3027/MSB3021 给出 list_commands/stop_command 建议");

        // ① UnknownPidMessage：保留「未找到 PID 」失败前缀（ToolFailure 按它判失败）+ 子进程线索
        var msg388 = BackgroundCommandRegistry.UnknownPidMessage(55820);
        var okMsg388 = msg388.StartsWith("未找到 PID 55820 的后台命令", StringComparison.Ordinal)
            && msg388.Contains("list_commands", StringComparison.Ordinal)
            && msg388.Contains("stop_command", StringComparison.Ordinal)
            && msg388.Contains("子进程", StringComparison.Ordinal)
            && msg388.Contains("MSB3027", StringComparison.Ordinal)
            && ToolFailure.IsFailure("stop_command", msg388);
        Console.WriteLine($"  UnknownPidMessage 文案 + 失败判定: {(okMsg388 ? "OK" : "FAIL")}");

        // ② stop_command / read_command_output / wait_command 三处对未知 PID 用同一份提示
        var reg388 = new BackgroundCommandRegistry();
        var stop388 = reg388.Stop(999999);
        var read388 = reg388.ReadOutput(999999);
        var wait388 = reg388.WaitAsync(999999, 1000, 10, CancellationToken.None).GetAwaiter().GetResult();
        var expected388 = BackgroundCommandRegistry.UnknownPidMessage(999999);
        var okSites388 = stop388 == expected388 && read388 == expected388 && wait388 == expected388;
        Console.WriteLine($"  stop/read/wait 三处共用提示: {(okSites388 ? "OK" : "FAIL")}");

        // ③ FailureHint：MSB3027 / MSB3021 → BuildOutputLockedAdvice（在「拒绝访问」规则之前命中）
        var locked388 = "退出码: 1\n标准输出:\n  正在生成...\n错误输出:\n"
            + "  error MSB3027: 无法将“E:\\proj\\bin\\ControlCenter.exe”复制到“E:\\proj\\out\\ControlCenter.exe”。"
            + "超出了重试计数 10。失败。文件被“ControlCenter (55820)”锁定。\n"
            + "  error MSB3021: 无法将文件“…\\ControlCenter.exe”复制到“…\\ControlCenter.dll”。The process cannot access the file because it is being used by another process.\n";
        var hint388 = FailureHint.For(locked388);
        var hint3021Only388 = FailureHint.For("error MSB3021: 无法将文件复制到目标。");
        var hintDenied388 = FailureHint.For("拒绝访问。");
        var okHint388 = hint388 == FailureHint.BuildOutputLockedAdvice
            && hint388.Contains("list_commands", StringComparison.Ordinal)
            && hint388.Contains("stop_command", StringComparison.Ordinal)
            && hint388.Contains("子进程", StringComparison.Ordinal)
            && hint3021Only388 == FailureHint.BuildOutputLockedAdvice
            && hintDenied388 == FailureHint.FileInUseAdvice;
        Console.WriteLine($"  MSB3027/MSB3021 建议 + 「拒绝访问」不受影响: {(okHint388 ? "OK" : "FAIL")}");
        if (!okHint388) Console.WriteLine($"    hint: {hint388?.Replace("\n", " | ")}");

        var ok388 = okMsg388 && okSites388 && okHint388;
        Console.WriteLine($"  【测试 3.388】{(ok388 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.389 show_intent(replaceGoal)：显式替换会话总目标；默认不覆盖
    // -----------------------------------------------------------------
    static void TestShowIntentReplaceGoal389()
    {
        Console.WriteLine("【测试 3.389】show_intent 新增 replaceGoal=true 才替换会话总目标；Schema 与契约同步");

        // ① DecisionLog.RecordObjective：默认只记第一次；replace=true 才覆盖
        var log389 = new DecisionLog();
        var okLog389 = log389.RecordObjective("旧目标")
            && log389.SessionObjective == "旧目标"
            && !log389.RecordObjective("子步骤")
            && log389.SessionObjective == "旧目标"
            && log389.RecordObjective("新目标", replace: true)
            && log389.SessionObjective == "新目标"
            && !log389.RecordObjective("新目标", replace: true);
        Console.WriteLine($"  RecordObjective 默认不覆盖 / replace 覆盖: {(okLog389 ? "OK" : "FAIL")}");

        // ② IntentionPlugin.ShowIntent：第二次默认不换总目标；第三次 replaceGoal=true 换成新目标
        var log389b = new DecisionLog();
        var plugin389 = new IntentionPlugin(log389b);
        var orig389 = Console.Out;
        var sw389a = new StringWriter();
        var sw389b = new StringWriter();
        var sw389c = new StringWriter();
        string ret389a, ret389b, ret389c;
        try
        {
            Console.SetOut(sw389a);
            ret389a = plugin389.ShowIntent("旧目标：把导出功能修好", "1.查导出 2.修 3.验证", IntentionPlugin.ExecutorKind.UserAction);
            Console.SetOut(sw389b);
            ret389b = plugin389.ShowIntent("子步骤：先定位导出报错", "1.只定位报错", IntentionPlugin.ExecutorKind.UserAction);
            Console.SetOut(sw389c);
            ret389c = plugin389.ShowIntent("新任务：重构导出模块", "1.重做导出 2.验证", IntentionPlugin.ExecutorKind.UserAction, replaceGoal: true);
        }
        finally { Console.SetOut(orig389); }

        var objAfterA389 = sw389a.ToString();
        var objAfterB389 = sw389b.ToString();
        var objAfterC389 = sw389c.ToString();
        var okFlow389 = log389b.SessionObjective == "新任务：重构导出模块"
            && ret389a.Length > 0 && ret389b.Length > 0 && ret389c.Length > 0
            && objAfterB389.Contains("总目标", StringComparison.Ordinal)
            && objAfterB389.Contains("旧目标：把导出功能修好", StringComparison.Ordinal)
            && !objAfterC389.Contains("旧目标：把导出功能修好", StringComparison.Ordinal)
            && log389b.CurrentPlan is { } plan389
            && plan389.Objective == "新任务：重构导出模块"
            && plan389.Understanding == "新任务：重构导出模块";
        Console.WriteLine($"  ShowIntent 子步骤保留旧总目标 / replaceGoal 换新目标: {(okFlow389 ? "OK" : "FAIL")}");
        if (!okFlow389) Console.WriteLine($"    第二次渲染含总目标: {objAfterB389.Contains("总目标", StringComparison.Ordinal)} / 第三次渲染残留旧目标: {objAfterC389.Contains("旧目标：把导出功能修好", StringComparison.Ordinal)} / CurrentPlan.Objective={log389b.CurrentPlan?.Objective}");

        // ③ 中间态：第二次 show_intent（默认 false）之后总目标仍是旧目标
        var log389c = new DecisionLog();
        var plugin389c = new IntentionPlugin(log389c);
        try
        {
            Console.SetOut(new StringWriter());
            plugin389c.ShowIntent("旧目标A", "1.甲 2.乙", IntentionPlugin.ExecutorKind.UserAction);
            plugin389c.ShowIntent("子步骤B", "1.子步", IntentionPlugin.ExecutorKind.UserAction);
        }
        finally { Console.SetOut(orig389); }
        var okMid389 = log389c.SessionObjective == "旧目标A"
            && log389c.CurrentPlan is { } planMid389
            && planMid389.Objective == "旧目标A"
            && planMid389.Understanding == "子步骤B";
        Console.WriteLine($"  默认参数不覆盖总目标（中间态）: {(okMid389 ? "OK" : "FAIL")}");

        // ④ Schema：replaceGoal 是布尔、非必填，描述带 (default value: False)
        var meta389 = ToolPlugin.FromObject(
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IntentionPlugin)),
            AgentService.ToolJsonOptions);
        var okSchema389 = false;
        var okContract389 = false;
        if (meta389.TryGetFunction("show_intent", out var fn389))
        {
            using var doc389 = JsonDocument.Parse(fn389.ParametersSchema);
            var props389 = doc389.RootElement.GetProperty("properties");
            var required389 = doc389.RootElement.GetProperty("required").EnumerateArray()
                .Select(e => e.GetString()).ToList();
            okSchema389 = props389.TryGetProperty("replaceGoal", out var rg389)
                && rg389.GetProperty("type").GetString() == "boolean"
                && (rg389.GetProperty("description").GetString() ?? "").Contains("(default value: False)", StringComparison.Ordinal)
                && !required389.Contains("replaceGoal")
                && fn389.Description.Contains("replaceGoal=true", StringComparison.Ordinal);
            okContract389 = ToolContracts.TryGet("show_intent", out var contract389)
                && contract389.Guidelines.Any(g => g.Contains("replaceGoal=true", StringComparison.Ordinal))
                && !required389.Contains("replaceGoal");
        }
        Console.WriteLine($"  Schema replaceGoal 布尔非必填 + 默认值说明: {(okSchema389 ? "OK" : "FAIL")}");
        Console.WriteLine($"  ToolContract / Description 写明 replaceGoal=true: {(okContract389 ? "OK" : "FAIL")}");

        // ⑤ 重复展示提醒保留旧断言片段，同时点出唯一的例外
        var repeat389 = IntentNudge.RepeatFormat();
        var okRepeat389 = repeat389.Contains("本轮你已经用 show_intent 展示过计划", StringComparison.Ordinal)
            && repeat389.Contains("不要再调用 show_intent", StringComparison.Ordinal)
            && IntentNudge.RepeatConsoleLine().Contains("不要再调 show_intent", StringComparison.Ordinal)
            && repeat389.Contains("replaceGoal=true", StringComparison.Ordinal);
        Console.WriteLine($"  RepeatFormat 保留标记 + 例外说明: {(okRepeat389 ? "OK" : "FAIL")}");

        var ok389 = okLog389 && okFlow389 && okMid389 && okSchema389 && okContract389 && okRepeat389;
        Console.WriteLine($"  【测试 3.389】{(ok389 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.390 ToolNameResolver 跨产品工具名别名（Task/Bash/Read/Write/Edit）
    // -----------------------------------------------------------------
    static void TestToolNameAliases390()
    {
        Console.WriteLine("【测试 3.390】ToolNameResolver 别名：原名落空时 Task/Bash/Read/Write/Edit 映射到等价工具");

        var catalog390 = new (string Plugin, string Function)[]
        {
            ("SubagentPlugin", "invoke_subagent"),
            ("CommandPlugin", "run_command"),
            ("FileSystemPlugin", "read_file"),
            ("FileSystemPlugin", "write_file"),
            ("FileSystemPlugin", "edit_file"),
            ("CommandPlugin", "list_commands"),
        };
        var pairs390 = new (string Alias, string Plugin, string Function)[]
        {
            ("Task", "SubagentPlugin", "invoke_subagent"),
            ("Bash", "CommandPlugin", "run_command"),
            ("bash", "CommandPlugin", "run_command"),
            ("Read", "FileSystemPlugin", "read_file"),
            ("Write", "FileSystemPlugin", "write_file"),
            ("Edit", "FileSystemPlugin", "edit_file"),
        };
        var okAliases390 = true;
        foreach (var (alias, plugin, function) in pairs390)
        {
            var r = ToolNameResolver.Resolve(null, alias, catalog390);
            var good = r.Kind == ToolNameResolver.Kind.Repaired
                && r.CanInvoke
                && r.Plugin == plugin
                && r.Function == function;
            if (!good)
            {
                okAliases390 = false;
                Console.WriteLine($"    别名 {alias}: 期望 {plugin}.{function}，实际 {r.Kind}/{r.Plugin}.{r.Function}");
            }
        }
        // 插件名给错时同样按别名改挂
        var wrongPlugin390 = ToolNameResolver.Resolve("CommandPlugin", "Task", catalog390);
        okAliases390 &= wrongPlugin390.Kind == ToolNameResolver.Kind.Repaired
            && wrongPlugin390.Plugin == "SubagentPlugin"
            && wrongPlugin390.Function == "invoke_subagent";
        Console.WriteLine($"  别名映射（大小写不敏感 / 插件名给错也可纠正）: {(okAliases390 ? "OK" : "FAIL")}");

        // Apply 保留 Id / Arguments，终端提示为「工具名纠正」
        var args390 = new ToolArguments { ["task"] = "x" };
        var call390 = new FunctionCallContent("Task", null, "call-390", args390);
        var res390 = ToolNameResolver.Resolve(null, "Task", catalog390);
        var fixed390 = ToolNameResolver.Apply(call390, res390);
        var okApply390 = fixed390.PluginName == "SubagentPlugin"
            && fixed390.FunctionName == "invoke_subagent"
            && fixed390.Id == "call-390"
            && ReferenceEquals(fixed390.Arguments, args390)
            && !ReferenceEquals(fixed390, call390)
            && ToolNameResolver.RepairNotice(null, "Task", res390)
                == "工具名纠正: Task → SubagentPlugin.invoke_subagent";
        Console.WriteLine($"  Apply 保留 Id/Arguments + 纠正提示: {(okApply390 ? "OK" : "FAIL")}");

        // 目标不在当前清单里 → Missing（别名不凭空造工具）
        var absentTarget390 = ToolNameResolver.Resolve(null, "Task",
            [("CommandPlugin", "run_command")]);
        var okAbsent390 = absentTarget390.Kind == ToolNameResolver.Kind.Missing && !absentTarget390.CanInvoke;
        Console.WriteLine($"  目标不在清单时仍报不存在: {(okAbsent390 ? "OK" : "FAIL")}");

        // 原名精确命中优先：清单里本来就有叫 Task 的工具时不走别名
        var exact390 = ToolNameResolver.Resolve(null, "Task",
            [("OtherPlugin", "Task"), ("SubagentPlugin", "invoke_subagent")]);
        var okExact390 = exact390.Kind == ToolNameResolver.Kind.Unchanged
            && exact390.Plugin is null
            && exact390.Function == "Task";
        Console.WriteLine($"  原名命中优先于别名: {(okExact390 ? "OK" : "FAIL")}");

        // 已有工具名与未知名字不受影响
        var existing390 = ToolNameResolver.Resolve(null, "run_command", catalog390);
        var unknown390 = ToolNameResolver.Resolve(null, "Foo", catalog390);
        var okOther390 = existing390.Kind == ToolNameResolver.Kind.Unchanged
            && existing390.Function == "run_command"
            && unknown390.Kind == ToolNameResolver.Kind.Missing;
        Console.WriteLine($"  已有工具名与未知名字行为不变: {(okOther390 ? "OK" : "FAIL")}");

        var ok390 = okAliases390 && okApply390 && okAbsent390 && okExact390 && okOther390;
        Console.WriteLine($"  【测试 3.390】{(ok390 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.391 工具静默忽略未声明参数 → 结果尾部追加警告（绑定语义不变）
    // -----------------------------------------------------------------
    static void TestUnknownToolArgs391()
    {
        Console.WriteLine("【测试 3.391】未声明参数警告：write_file 的 path/x、list_files 的 path/recursive、run_build 的 path");

        var temp391 = Path.Combine(Path.GetTempPath(), "skagent-e2e-391-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp391);
            var fs391 = new FileSystemPlugin(temp391);
            var build391 = new BuildPlugin(temp391);
            var tools391 = new ToolRegistry();
            tools391.Plugins.Add(ToolPlugin.FromObject(fs391, "FileSystemPlugin"));
            tools391.Plugins.Add(ToolPlugin.FromObject(build391, "BuildPlugin"));

            // ① write_file 收到 {path, content(截断), x(剩余内容)}：工具仍成功（SK 语义不变），尾部警告点名 x
            var writePath391 = Path.Combine(temp391, "w.txt");
            var writeArgs391 = new ToolArguments { ["path"] = writePath391, ["content"] = "前半段", ["x"] = "后半段" };
            var writeCall391 = new FunctionCallContent("write_file", "FileSystemPlugin", "c391-1", writeArgs391);
            var writeResult391 = UnknownToolArgs.InvokeAsync(tools391, writeCall391, CancellationToken.None).GetAwaiter().GetResult();
            var writeText391 = writeResult391.Result?.ToString() ?? "";
            var okWrite391 = writeText391.Contains(UnknownToolArgs.Marker, StringComparison.Ordinal)
                && writeText391.Contains("`x`", StringComparison.Ordinal)
                && !writeText391.Contains("`path`", StringComparison.Ordinal)
                && writeText391.Contains("`write_file` 只接受", StringComparison.Ordinal)
                && writeText391.Contains("文件可能不完整", StringComparison.Ordinal)
                && File.ReadAllText(writePath391) == "前半段";
            Console.WriteLine($"  write_file 多余键 x 警告 + 写到文件的是已声明 content: {(okWrite391 ? "OK" : "FAIL")}");
            if (!okWrite391) Console.WriteLine($"    text: {writeText391.Replace("\n", " | ")}");

            // 警告在尾部 → 首行仍是工具原结果，失败判定不受影响（写成功不算失败）
            var okFirstLine391 = !ToolFailure.IsFailure(writeCall391, writeText391)
                && writeText391.StartsWith("已写入", StringComparison.Ordinal);
            Console.WriteLine($"  警告不污染首行、不算失败: {(okFirstLine391 ? "OK" : "FAIL")}");

            // ② list_files 传 path / recursive：两个都点名，并给出正确的 dir / glob 提示
            var listArgs391 = new ToolArguments { ["path"] = temp391, ["recursive"] = "true" };
            var listCall391 = new FunctionCallContent("list_files", "FileSystemPlugin", "c391-2", listArgs391);
            var listText391 = UnknownToolArgs.InvokeAsync(tools391, listCall391, CancellationToken.None).GetAwaiter().GetResult().Result?.ToString() ?? "";
            var okList391 = listText391.Contains(UnknownToolArgs.Marker, StringComparison.Ordinal)
                && listText391.Contains("`path`", StringComparison.Ordinal)
                && listText391.Contains("`recursive`", StringComparison.Ordinal)
                && listText391.Contains("list_files 用 dir 指定目录", StringComparison.Ordinal)
                && listText391.Contains("glob", StringComparison.Ordinal);
            Console.WriteLine($"  list_files 的 path/recursive 警告 + 别名提示: {(okList391 ? "OK" : "FAIL")}");
            if (!okList391) Console.WriteLine($"    text: {listText391.Replace("\n", " | ")}");

            // ③ run_build 传 path：提示用 target
            var buildArgs391 = new ToolArguments { ["path"] = temp391 };
            var buildCall391 = new FunctionCallContent("run_build", "BuildPlugin", "c391-3", buildArgs391);
            var buildText391 = UnknownToolArgs.InvokeAsync(tools391, buildCall391, CancellationToken.None).GetAwaiter().GetResult().Result?.ToString() ?? "";
            var okBuild391 = buildText391.Contains(UnknownToolArgs.Marker, StringComparison.Ordinal)
                && buildText391.Contains("run_build 用 target 指定目录/项目", StringComparison.Ordinal);
            Console.WriteLine($"  run_build 的 path 警告: {(okBuild391 ? "OK" : "FAIL")}");
            if (!okBuild391) Console.WriteLine($"    text: {buildText391.Replace("\n", " | ")}");

            // ④ 正常参数（含大小写差异）不报：大小写不敏感按已声明处理
            var goodArgs391 = new ToolArguments { ["PATH"] = writePath391, ["Content"] = "ok" };
            var goodCall391 = new FunctionCallContent("write_file", "FileSystemPlugin", "c391-4", goodArgs391);
            var goodText391 = UnknownToolArgs.InvokeAsync(tools391, goodCall391, CancellationToken.None).GetAwaiter().GetResult().Result?.ToString() ?? "";
            var okGood391 = !goodText391.Contains(UnknownToolArgs.Marker, StringComparison.Ordinal);
            Console.WriteLine($"  参数名大小写不敏感、不漏报: {(okGood391 ? "OK" : "FAIL")}");

            // ⑤ MCP 工具（ToolFunction.Create 的 AllowUnknownArguments）：不报未声明参数
            var mcp391 = ToolFunction.Create("do_thing", "MCP 透传",
                (_, _) => ValueTask.FromResult<object?>("mcp ok"));
            var mcpPlugin391 = new ToolPlugin("mcpdemo", "MCP", [mcp391]);
            var mcpTools391 = new ToolRegistry([mcpPlugin391]);
            var mcpCall391 = new FunctionCallContent("do_thing", "mcpdemo", "c391-5",
                new ToolArguments { ["extra"] = "1" });
            var mcpText391 = UnknownToolArgs.InvokeAsync(mcpTools391, mcpCall391, CancellationToken.None).GetAwaiter().GetResult().Result?.ToString() ?? "";
            var okMcp391 = mcpTools391.TryGetFunction("mcpdemo", "do_thing", out var mcpBound)
                && mcpBound.AllowUnknownArguments
                && mcpText391 == "mcp ok"
                && UnknownToolArgs.Undeclared(mcpTools391, mcpCall391).Count == 0;
            Console.WriteLine($"  MCP 工具透传、不报未声明参数: {(okMcp391 ? "OK" : "FAIL")}");

            // ⑥ 生成器工具（FromGenerated）不允许透传、无参数工具声明清单为空
            var okGen391 = tools391.TryGetFunction("FileSystemPlugin", "write_file", out var genFn)
                && !genFn.AllowUnknownArguments;
            var emptyArgs391 = new FunctionCallContent("write_file", "FileSystemPlugin", "c391-6",
                new ToolArguments { ["path"] = "a", ["content"] = "b" });
            var okNone391 = UnknownToolArgs.Undeclared(tools391, emptyArgs391).Count == 0
                && UnknownToolArgs.AppendWarning(tools391, emptyArgs391, "ok") is null;
            Console.WriteLine($"  生成器工具不透传、全部声明时无警告: {(okGen391 && okNone391 ? "OK" : "FAIL")}");

            var ok391 = okWrite391 && okFirstLine391 && okList391 && okBuild391 && okGood391 && okMcp391
                && okGen391 && okNone391;
            Console.WriteLine($"  【测试 3.391】{(ok391 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(temp391, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.392 混合编码逐行解码 + dotnet test 中文汇总/失败用例（会话 20261224-114818）
    // -----------------------------------------------------------------
    static async Task TestMixedEncodingTestSummary392()
    {
        Console.WriteLine("【测试 3.392】UTF-8/GBK 混排输出逐行解码、dotnet test 中文汇总与 run_tests 失败措辞");

        var gbk392 = Encoding.GetEncoding("GBK");
        var utf8Line392 = "  VolCurTest.Core -> E:\\src\\VolCurTest.Core\\bin\\Release\\net10.0\\VolCurTest.Core.dll\n";
        var utf8Zh392 = "正在确定要还原的项目…\n";
        var gbkPass392 = "已通过! - 失败:     0，通过:    15，已跳过:     0，总计:    15，持续时间: 1 s - VolCurTest.Tests.dll (net10.0)\n";
        var gbkFailLine392 = "失败 VolCurTest.Tests.MeterClientTests.ReadValueAsync_AppliesScaleAndOffset [6 ms]\n";
        var gbkErr392 = "错误消息:\n   System.InvalidOperationException : 电压表读取响应校验失败（寄存器 0）\n";
        var gbkFailSum392 = "失败!  - 失败:     2，通过:    13，已跳过:     0，总计:    15，持续时间: 1 s - VolCurTest.Tests.dll (net10.0)\n";

        var mixedBytes392 = Encoding.UTF8.GetBytes(utf8Line392 + utf8Zh392)
            .Concat(gbk392.GetBytes(gbkPass392 + gbkFailLine392 + gbkErr392 + gbkFailSum392))
            .ToArray();

        // ① DecodeMixedLines：逐行识别，两种编码的文本都还原（整段判定会把 UTF-8 行解成「鎬诲叡…」）
        var mixedText392 = FileSystemPlugin.DecodeMixedLines(mixedBytes392);
        var okMixed392 = mixedText392.Contains(utf8Line392.Trim(), StringComparison.Ordinal)
            && mixedText392.Contains("正在确定要还原的项目…", StringComparison.Ordinal)
            && mixedText392.Contains("已通过! - 失败:     0，通过:    15", StringComparison.Ordinal)
            && mixedText392.Contains("失败 VolCurTest.Tests.MeterClientTests.ReadValueAsync_AppliesScaleAndOffset", StringComparison.Ordinal)
            && mixedText392.Contains("电压表读取响应校验失败（寄存器 0）", StringComparison.Ordinal)
            && !mixedText392.Contains('\uFFFD');
        Console.WriteLine($"  混合编码逐行解码: {(okMixed392 ? "OK" : "FAIL")}");
        if (!okMixed392) Console.WriteLine($"    text: {mixedText392}");

        // 单一编码 / BOM / UTF-16 / 空输入走原路径，结果与 DecodeWithEncoding 逐字一致
        var pureUtf8Bytes392 = Encoding.UTF8.GetBytes("中文 UTF-8 行\n第二行\n");
        var pureGbkBytes392 = gbk392.GetBytes("中文 GBK 行\n第二行\n");
        var bomUtf8392 = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("带 BOM 行\n")).ToArray();
        var u16Bytes392 = new UnicodeEncoding(false, false).GetBytes("宽字符输出\n第二行\n");
        var okSame392 = FileSystemPlugin.DecodeMixedLines(pureUtf8Bytes392) == "中文 UTF-8 行\n第二行\n"
            && FileSystemPlugin.DecodeMixedLines(pureGbkBytes392) == "中文 GBK 行\n第二行\n"
            && FileSystemPlugin.DecodeMixedLines(bomUtf8392) == "带 BOM 行\n"
            && FileSystemPlugin.DecodeMixedLines(u16Bytes392) == "宽字符输出\n第二行\n"
            && FileSystemPlugin.DecodeMixedLines([]) == "";
        Console.WriteLine($"  单一编码/BOM/UTF-16 回归: {(okSame392 ? "OK" : "FAIL")}");

        // ② OutputCapture.ReadText 走逐行解码（run_command / run_tool / run_build 的结果都经这里）
        var dir392 = Path.Combine(Path.GetTempPath(), "skagent-e2e-392-" + Guid.NewGuid().ToString("N")[..8]);
        var okCapture392 = false;
        var okRun392 = false;
        try
        {
            Directory.CreateDirectory(dir392);
            var capPath392 = Path.Combine(dir392, "mixed.out");
            using (var cap392 = new CommandPlugin.OutputCapture(capPath392))
            {
                cap392.Write(mixedBytes392, mixedBytes392.Length);
                var read392 = cap392.ReadText();
                okCapture392 = read392.Contains("已通过! - 失败:     0，通过:    15", StringComparison.Ordinal)
                    && read392.Contains("正在确定要还原的项目…", StringComparison.Ordinal)
                    && !read392.Contains('\uFFFD');
            }
            Console.WriteLine($"  OutputCapture 逐行解码: {(okCapture392 ? "OK" : "FAIL")}");

            // 真实 run_command：脚本先 type UTF-8 文件再 type GBK 文件（cmd 的 type 原样写字节）
            File.WriteAllBytes(Path.Combine(dir392, "mixed-utf8.txt"), Encoding.UTF8.GetBytes("所有项目均是最新的，无法还原。\n"));
            File.WriteAllBytes(Path.Combine(dir392, "mixed-gbk.txt"), gbk392.GetBytes("已通过! - 失败:     0，通过:    15，已跳过:     0，总计:    15\n"));
            string script392;
            if (OperatingSystem.IsWindows())
            {
                script392 = Path.Combine(dir392, "mixed.cmd");
                File.WriteAllText(script392, "@echo off\r\ntype \"%~dp0mixed-utf8.txt\"\r\ntype \"%~dp0mixed-gbk.txt\"\r\n", Encoding.ASCII);
                script392 = $"\"{script392}\"";
            }
            else
            {
                script392 = Path.Combine(dir392, "mixed.sh");
                File.WriteAllText(script392, "#!/bin/sh\nd=\"$(dirname \"$0\")\"\ncat \"$d/mixed-utf8.txt\"\ncat \"$d/mixed-gbk.txt\"\n");
                script392 = $"sh \"{script392}\"";
            }
            var cmd392 = new CommandPlugin(dir392, dir392);
            var run392 = await cmd392.RunCommandAsync(script392, 15000);
            okRun392 = run392.Contains("所有项目均是最新的，无法还原。", StringComparison.Ordinal)
                && run392.Contains("已通过! - 失败:     0，通过:    15", StringComparison.Ordinal)
                && !run392.Contains('\uFFFD');
            Console.WriteLine($"  run_command 混排输出: {(okRun392 ? "OK" : "FAIL")}");
            if (!okRun392) Console.WriteLine($"    run: {run392}");
        }
        finally
        {
            try { Directory.Delete(dir392, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }

        // ③ ParseTestSummary：中文汇总行（已通过/失败）+ 中文失败用例名（`失败 <name> [6 ms]`）
        var zhPass392 = BuildPlugin.ParseTestSummary(mixedText392);
        var zhFail392 = BuildPlugin.ParseTestSummary(gbk392.GetString(gbk392.GetBytes(gbkFailLine392 + gbkErr392 + gbkFailSum392)));
        var okZhSummary392 = zhPass392 is { Passed: 15, Failed: 0, Skipped: 0, Total: 15 }
            && zhFail392 is { Passed: 13, Failed: 2, Skipped: 0, Total: 15 }
            && zhFail392.Failures.Contains("VolCurTest.Tests.MeterClientTests.ReadValueAsync_AppliesScaleAndOffset");
        // 全角逗号/冒号变体也认；英文汇总回归
        var zhComma392 = BuildPlugin.ParseTestSummary("失败! - 失败: 2, 通过: 13, 已跳过: 0, 总计: 15");
        var en392 = BuildPlugin.ParseTestSummary("Failed!  - Failed:     1, Passed:     2, Skipped: 0, Total: 3");
        var okZhSummary392b = zhComma392 is { Passed: 13, Failed: 2, Total: 15 }
            && en392 is { Passed: 2, Failed: 1, Total: 3 };
        Console.WriteLine($"  dotnet 中文汇总解析: {(okZhSummary392 && okZhSummary392b ? "OK" : "FAIL")}");
        if (!(okZhSummary392 && okZhSummary392b))
            Console.WriteLine($"    pass: {zhPass392} / fail: {zhFail392} / comma: {zhComma392} / en: {en392}");

        // ④ run_tests 失败措辞：退出码 1 是测试失败而非构建失败（3.379 的默认「构建失败」不变）
        var warnOnly392 = "C:\\src\\App\\A.cs(10,5): warning CS0618: 'Foo' is obsolete [C:\\src\\App\\App.csproj]\n"
            + "Unhandled exception. System.InvalidOperationException: boom\n";
        var testWarn392 = BuildPlugin.RenderDiagnostics(warnOnly392, preferErrors: true, failureLabel: "测试失败");
        var buildWarn392 = BuildPlugin.RenderDiagnostics(warnOnly392, preferErrors: true);
        var testUnparsed392 = BuildPlugin.RenderDiagnostics("no diagnostics here\n", preferErrors: true, failureLabel: "测试失败");
        var buildUnparsed392 = BuildPlugin.RenderDiagnostics("no diagnostics here\n", preferErrors: true);
        var okLabel392 = testWarn392.Contains("测试失败但只解析出警告", StringComparison.Ordinal)
            && !testWarn392.Contains("构建失败但只解析出警告", StringComparison.Ordinal)
            && buildWarn392.Contains("构建失败但只解析出警告", StringComparison.Ordinal)
            && testUnparsed392.Contains("测试失败时失败用例与断言消息通常在下方输出尾部", StringComparison.Ordinal)
            && !buildUnparsed392.Contains("测试失败时失败用例与断言消息", StringComparison.Ordinal);
        Console.WriteLine($"  run_tests 失败措辞（不误报构建失败）: {(okLabel392 ? "OK" : "FAIL")}");
        if (!okLabel392) Console.WriteLine($"    test: {testWarn392}\n    unparsed: {testUnparsed392}");

        var ok392 = okMixed392 && okSame392 && okCapture392 && okRun392 && okZhSummary392 && okZhSummary392b && okLabel392;
        Console.WriteLine($"  【测试 3.392】{(ok392 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.393 read_json_path 支持 JSONPath 根标记 $ / $.a.b / $[0]（会话 20261224-114818）
    // -----------------------------------------------------------------
    static void TestReadJsonPathRoot393()
    {
        Console.WriteLine("【测试 3.393】read_json_path 接受 $ 根（$、$.a.b、$[0]、$['k']）");

        var dir393 = Path.Combine(Path.GetTempPath(), "skagent-e2e-393-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(dir393);
            File.WriteAllText(Path.Combine(dir393, "data.json"),
                "{\"ContractInfo\":{\"LegalRep\":\"张三\",\"Items\":[{\"name\":\"甲\"},{\"name\":\"乙\"}]},\"n\":3}",
                new UTF8Encoding(false));
            var fs393 = new FileSystemPlugin(dir393, approveChanges: false);

            // ① $ 返回根对象片段；$.a.b 等同 a.b；$[0] / $.Items[0].name 正常导航
            var root393 = fs393.ReadJsonPath("data.json", "$");
            var nested393 = fs393.ReadJsonPath("data.json", "$.ContractInfo.LegalRep");
            var plain393 = fs393.ReadJsonPath("data.json", "ContractInfo.LegalRep");
            var arrNested393 = fs393.ReadJsonPath("data.json", "$.ContractInfo.Items[1].name");
            var okPos393 = root393.Contains("ContractInfo", StringComparison.Ordinal)
                && root393.Contains("张三", StringComparison.Ordinal)
                && root393.StartsWith('{')
                && nested393 == "张三" && plain393 == "张三"
                && arrNested393 == "乙";
            Console.WriteLine($"  $ 根 / $ 前缀导航: {(okPos393 ? "OK" : "FAIL")}");
            if (!okPos393) Console.WriteLine($"    root={root393} nested={nested393} arr={arrNested393}");

            // ② 下标开头、空白、不存在的字段保持一致（$ 剥完后为空 → 根；$ 拼错字段仍报未找到）
            var rootArr393 = fs393.ReadJsonPath("data.json", " $.ContractInfo.Items[0].name ");
            var missing393 = fs393.ReadJsonPath("data.json", "$.NoSuch.Key");
            var bareDollar393 = fs393.ReadJsonPath("data.json", "$.");
            var empty393 = fs393.ReadJsonPath("data.json", "");
            var okNeg393 = rootArr393 == "甲"
                && missing393 == "未找到字段: $.NoSuch.Key"
                && bareDollar393.Contains("ContractInfo", StringComparison.Ordinal)
                && empty393.Contains("ContractInfo", StringComparison.Ordinal);
            Console.WriteLine($"  $ 空路径/拼错字段/空白: {(okNeg393 ? "OK" : "FAIL")}");
            if (!okNeg393) Console.WriteLine($"    arr={rootArr393} missing={missing393} bare={bareDollar393}");

            // ③ 非对象根（数组 / 标量）用 $ 也能取；纯导航函数回归（null / 不存在）
            var node393 = JsonNode.Parse("[10,20]")!;
            var arrNode393 = FileSystemPlugin.NavigateJsonPath(node393, "$[1]");
            var arrNodePlain393 = FileSystemPlugin.NavigateJsonPath(node393, "[1]");
            var scalarNode393 = FileSystemPlugin.NavigateJsonPath(JsonNode.Parse("42")!, "$");
            var okFn393 = arrNode393?.GetValue<int>() == 20
                && arrNodePlain393?.GetValue<int>() == 20
                && scalarNode393?.GetValue<int>() == 42
                && FileSystemPlugin.NavigateJsonPath(node393, "$.x") is null;
            Console.WriteLine($"  NavigateJsonPath 纯函数回归: {(okFn393 ? "OK" : "FAIL")}");

            var ok393 = okPos393 && okNeg393 && okFn393;
            Console.WriteLine($"  【测试 3.393】{(ok393 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir393, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.394 构建产物目录放行：目标写出 bin/obj 等目录名（或 path 指进去）时 glob/grep/replace 不再剪枝，
    //       零结果说明只点名本次真正跳过的那一类（会话 20261224-114818）
    // -----------------------------------------------------------------
    static void TestGlobBuildOutput394()
    {
        Console.WriteLine("【测试 3.394】构建产物目录（bin/obj/...）明确指向时放行 + 零结果说明分依赖/产物");

        var dir394 = Path.Combine(Path.GetTempPath(), "skagent-e2e-394-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            void Write394(string rel, string text)
            {
                var full = Path.Combine(dir394, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text, new UTF8Encoding(false));
            }

            Write394("src/App.cs", "class App { }\n");
            Write394("src/VolCurTest.App/bin/Release/net10.0-windows/VolCurTest.App.exe", "MZ-exe-marker394");
            Write394("src/VolCurTest.App/bin/Release/net10.0-windows/VolCurTest.App.dll", "MZ-dll-marker394");
            Write394("node_modules/pkg/x.json", "{\"marker\":\"needle394\"}");
            Write394("obj/Debug/net10.0/gen.cs", "class Gen { int BinNeedle394; }\n");
            var fs394 = new FileSystemPlugin(dir394, approveChanges: false);

            // ① 默认仍跳过构建产物（回归 3.12 / 3.256）
            var g1a = fs394.Glob("**/*.exe");
            var okDefault394 = g1a.Contains("\"count\": 0")
                && g1a.Contains("依赖目录") && g1a.Contains("构建产物");   // 默认两类的剪枝都说明
            Console.WriteLine($"  默认跳过构建产物（两类剪枝都说明）: {(okDefault394 ? "OK" : "FAIL")}");
            if (!okDefault394) Console.WriteLine($"    g1a={g1a.ReplaceLineEndings(" | ")}");

            // ② pattern 写出 bin 目录名 → 放行
            var g2a = fs394.Glob("src/VolCurTest.App/bin/Release/**/*.exe");
            var g2b = fs394.Glob("**/bin/**/VolCurTest.App.exe");
            var okPattern394 = g2a.Contains("src/VolCurTest.App/bin/Release/net10.0-windows/VolCurTest.App.exe")
                && g2b.Contains("VolCurTest.App.exe") && !g2a.Contains("VolCurTest.App.dll");
            Console.WriteLine($"  pattern 写出 bin 目录名放行: {(okPattern394 ? "OK" : "FAIL")}");
            if (!okPattern394) Console.WriteLine($"    g2a={g2a.ReplaceLineEndings(" | ")}\n    g2b={g2b.ReplaceLineEndings(" | ")}");

            // ③ path 直接指进 bin/Release → 放行；obj 里的源码同样
            var g3a = fs394.Glob("*.exe", path: "src/VolCurTest.App/bin/Release/net10.0-windows");
            var g3b = fs394.Glob("**/*.cs", path: "obj");
            var okPath394 = g3a.Contains("VolCurTest.App.exe")
                && g3b.Contains("obj/Debug/net10.0/gen.cs");
            Console.WriteLine($"  path 指进构建产物目录放行: {(okPath394 ? "OK" : "FAIL")}");
            if (!okPath394) Console.WriteLine($"    g3a={g3a.ReplaceLineEndings(" | ")}\n    g3b={g3b.ReplaceLineEndings(" | ")}");

            // ④ includeDependencies=true 只放行依赖，仍不翻构建产物（3.256 g2 语义不变）
            var g4a = fs394.Glob("**/x.json", includeDependencies: true);
            var g4b = fs394.Glob("**/*.exe", includeDependencies: true);
            var okInclude394 = g4a.Contains("node_modules/pkg/x.json")
                && !fs394.Glob("**/package.json", includeDependencies: true).Contains("VolCurTest.App.dll")
                && !g4b.Contains("VolCurTest.App.exe");
            Console.WriteLine($"  includeDependencies 不翻构建产物: {(okInclude394 ? "OK" : "FAIL")}");
            if (!okInclude394) Console.WriteLine($"    g4b={g4b.ReplaceLineEndings(" | ")}");

            // ⑤ 零结果说明按实际跳过的类别动态生成
            var g5a = fs394.Glob("**/*.nope");
            var okNoteBoth394 = g5a.Contains("\"count\": 0")
                && g5a.Contains("依赖目录") && g5a.Contains("includeDependencies")
                && g5a.Contains("构建产物") && g5a.Contains("bin/Release");
            // path 指到 src/：src 下只剪到 bin（构建产物），没有 node_modules 目录被剪——
            // 零结果说明只点名**真正遇到并剪掉**的类别，不再误报「依赖目录 / includeDependencies」（3.404）。
            var g5b = fs394.Glob("**/*.nope", path: "src");
            var okNoteSub394 = g5b.Contains("构建产物") && !g5b.Contains("依赖目录")
                && g5b.Contains("path（src）");
            var g5c = fs394.Glob("**/*.nope", includeDependencies: true);
            var okNoteBuildOnly394 = g5c.Contains("构建产物")
                && !g5c.Contains("includeDependencies")
                && !g5c.Contains("依赖目录");
            Console.WriteLine($"  零结果说明按实际跳过类别生成: {(okNoteBoth394 && okNoteSub394 && okNoteBuildOnly394 ? "OK" : "FAIL")}");
            if (!(okNoteBoth394 && okNoteSub394 && okNoteBuildOnly394))
                Console.WriteLine($"    g5a={g5a.ReplaceLineEndings(" | ")}\n    g5b={g5b.ReplaceLineEndings(" | ")}\n    g5c={g5c.ReplaceLineEndings(" | ")}");

            // ⑥ grep 同一口径：path 指进 bin / glob 写出 bin 放行；默认仍跳过并说明
            var gr6a = fs394.Grep("marker394", path: "src/VolCurTest.App/bin");
            var gr6b = fs394.Grep("BinNeedle394", glob: "obj/**");
            var gr6c = fs394.Grep("marker394");
            var okGrep394 = gr6a.Contains("VolCurTest.App.exe")
                && gr6b.Contains("gen.cs")
                && gr6c.StartsWith("未找到匹配")
                && gr6c.Contains("依赖目录") && gr6c.Contains("构建产物目录");
            Console.WriteLine($"  grep 同一口径（path/glob 指向、默认跳过并说明）: {(okGrep394 ? "OK" : "FAIL")}");
            if (!okGrep394) Console.WriteLine($"    gr6a={gr6a.ReplaceLineEndings(" | ")}\n    gr6b={gr6b.ReplaceLineEndings(" | ")}\n    gr6c={gr6c.ReplaceLineEndings(" | ")}");

            // ⑦ replace_in_files 同一口径：path 指进 bin 可预览命中
            var rp7 = fs394.ReplaceInFiles("marker394", "changed394", path: "src/VolCurTest.App/bin");
            var rp7b = fs394.ReplaceInFiles("BinNeedle394", "changed394", path: "obj");
            var okReplace394 = rp7.Contains("[预览]") && rp7.Contains("VolCurTest.App.exe")
                && rp7b.Contains("gen.cs");
            Console.WriteLine($"  replace_in_files 同一口径: {(okReplace394 ? "OK" : "FAIL")}");
            if (!okReplace394) Console.WriteLine($"    rp7={rp7.ReplaceLineEndings(" | ")}\n    rp7b={rp7b.ReplaceLineEndings(" | ")}");

            // ⑧ 纯函数判定
            var okFn394 = FileSystemPlugin.AllowsBuildOutputs("**/bin/**/*.exe", null)
                && FileSystemPlugin.AllowsBuildOutputs("**/*.cs", "src/App/bin/Release")
                && FileSystemPlugin.AllowsBuildOutputs("**/*.cs", "obj")
                && !FileSystemPlugin.AllowsBuildOutputs("**/*.cs", null)
                && !FileSystemPlugin.AllowsBuildOutputs("**/*.cs", "src")
                && FileSystemPlugin.ShouldPruneIgnoredDirs("**/*.cs", "bin")   // 3.256 语义不变
                && FileSystemPlugin.GlobSkippedDirNote(false, false) == ""
                && FileSystemPlugin.GlobSkippedDirNote(true, false).Contains("includeDependencies")
                && !FileSystemPlugin.GlobSkippedDirNote(true, false).Contains("构建产物")
                && FileSystemPlugin.GlobSkippedDirNote(false, true).Contains("构建产物")
                && !FileSystemPlugin.GlobSkippedDirNote(false, true).Contains("includeDependencies")
                && FileSystemPlugin.GlobSkippedDirNote(true, true).Contains("依赖目录")
                && FileSystemPlugin.GlobSkippedDirNote(true, true).Contains("bin / obj")
                && FileSystemPlugin.GrepSkippedDirNote(false, false) == ""
                && FileSystemPlugin.GrepSkippedDirNote(true, false).Contains("依赖目录")
                && FileSystemPlugin.GrepSkippedDirNote(false, true).Contains("构建产物目录")
                && FileSystemPlugin.GrepSkippedDirNote(true, true).Contains("依赖目录")
                && FileSystemPlugin.GrepSkippedDirNote(true, true).Contains("构建产物目录");
            Console.WriteLine($"  纯函数判定: {(okFn394 ? "OK" : "FAIL")}");

            var ok394 = okDefault394 && okPattern394 && okPath394 && okInclude394
                && okNoteBoth394 && okNoteSub394 && okNoteBuildOnly394
                && okGrep394 && okReplace394 && okFn394;
            Console.WriteLine($"  【测试 3.394】{(ok394 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir394, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.395 项目可写技能根：<WorkingRoot>/.skagent/Skills
    // -----------------------------------------------------------------
    static void TestProjectWritableSkillRoot395()
    {
        Console.WriteLine("【测试 3.395】项目可写技能根（.skagent/Skills）：create/edit/delete 落项目，只读来源如实报错，优先级与签名");

        var dir395 = Path.Combine(Path.GetTempPath(), "skagent-e2e-395-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var assetSkills395 = Path.Combine(dir395, "asset-skills");
            var pluginSkills395 = Path.Combine(dir395, "plugin-skills");
            var proj395 = Path.Combine(dir395, "project");
            var writable395 = Path.Combine(proj395, ".skagent", "Skills");
            var claudeSkills395 = Path.Combine(proj395, ".claude", "skills");

            WriteE2EFile(Path.Combine(assetSkills395, "asset-only", "SKILL.md"),
                "---\nname: asset-only\ndescription: 资产技能\n---\n\n# 资产技能内容\n");
            WriteE2EFile(Path.Combine(assetSkills395, "shared-skill", "SKILL.md"),
                "---\nname: shared-skill\ndescription: 资产版\n---\n\n# 资产版内容\n");
            WriteE2EFile(Path.Combine(claudeSkills395, "cat", "claude-only.md"),
                "---\nname: claude-only\ndescription: claude 技能\n---\n\n# claude 技能内容\n");
            WriteE2EFile(Path.Combine(pluginSkills395, "plugin-only", "SKILL.md"),
                "---\nname: plugin-only\ndescription: 插件技能\n---\n\n# 插件技能内容\n");

            var plugin395 = new SkillRegistryPlugin(assetSkills395, proj395, [pluginSkills395]);
            plugin395.SetProjectExtraRoots([claudeSkills395]);
            plugin395.SetProjectWritableRoot(writable395);

            // ① create 落项目可写根（不是安装目录资产根），可读、可改、可删
            var created395 = plugin395.CreateSkill("made-skill", "新建技能", "# 新建内容");
            var madePath395 = Path.Combine(writable395, "made-skill", "SKILL.md");
            var okCreate395 = created395 == "技能创建成功: made-skill"
                && File.Exists(madePath395)
                && !Directory.Exists(Path.Combine(assetSkills395, "made-skill"))
                && File.ReadAllText(madePath395).Contains("description: 新建技能");
            var readMade395 = plugin395.ReadSkill("made-skill");
            var editMade395 = plugin395.EditSkill("made-skill", "# 改后内容\n");
            var okEdit395 = editMade395 == "技能已更新: made-skill"
                && File.ReadAllText(madePath395).Contains("改后内容")
                && readMade395.Contains(Path.Combine(writable395, "made-skill"))
                && readMade395.Contains("新建内容");
            var deleteMade395 = plugin395.DeleteSkill("made-skill");
            var okDelete395 = deleteMade395 == "技能已删除: made-skill"
                && !Directory.Exists(Path.Combine(writable395, "made-skill"));
            Console.WriteLine($"  创建/编辑/删除落项目可写根: {((okCreate395 && okEdit395 && okDelete395) ? "OK" : "FAIL")}");
            if (!(okCreate395 && okEdit395 && okDelete395))
                Console.WriteLine($"    create={created395} / edit={editMade395} / delete={deleteMade395}");

            // ② 列举：来源标注正确
            var pluginList395 = ReadSkillList(plugin395);
            var okSources395 = pluginList395.Count == 4
                && pluginList395.Single(x => x.Name == "asset-only").Source == "项目"
                && pluginList395.Single(x => x.Name == "claude-only").Source == "项目（.claude）"
                && pluginList395.Single(x => x.Name == "plugin-only").Source == "插件"
                && pluginList395.Single(x => x.Name == "shared-skill").Description == "资产版";
            Console.WriteLine($"  来源标注（项目/项目（.claude）/插件）: {(okSources395 ? "OK" : "FAIL")}");
            if (!okSources395) Console.WriteLine($"    list={string.Join(" | ", pluginList395.Select(x => $"{x.Name}:{x.Source}:{x.Description}"))}");

            // ③ 只读来源：编辑/删除/同名创建都如实说明来源，并提示直接改对应目录
            var editClaude395 = plugin395.EditSkill("claude-only", "# 改");
            var deleteClaude395 = plugin395.DeleteSkill("claude-only");
            var createDupClaude395 = plugin395.CreateSkill("claude-only", "x", "# x");
            var okReadonly395 = editClaude395.Contains("来自项目（.claude）（只读）")
                && deleteClaude395.Contains("来自项目（.claude）（只读）")
                && createDupClaude395.Contains("来自项目（.claude），只读")
                && !File.Exists(Path.Combine(writable395, "claude-only", "SKILL.md"))
                && File.ReadAllText(Path.Combine(claudeSkills395, "cat", "claude-only.md")).Contains("claude 技能内容");
            Console.WriteLine($"  只读来源（.claude）错误文案与不越权写: {(okReadonly395 ? "OK" : "FAIL")}");

            // ④ 优先级：可写项目 > 资产（同名时只列可写那份、编辑/删除只动可写那份，删完回落到资产）
            var sharedWritable395 = Path.Combine(writable395, "shared-skill", "SKILL.md");
            WriteE2EFile(sharedWritable395, "---\nname: shared-skill\ndescription: 可写版\n---\n\n# 可写版内容\n");
            var listAfterShared395 = ReadSkillList(plugin395);
            var sharedInfo395 = listAfterShared395.Single(x => x.Name == "shared-skill");
            var okPrecedence395 = sharedInfo395.Description == "可写版" && sharedInfo395.Source == "项目"
                && sharedInfo395.Path == sharedWritable395
                && plugin395.ReadSkill("shared-skill").Contains("可写版内容");
            var dupCreate395 = plugin395.CreateSkill("shared-skill", "x", "# x");
            okPrecedence395 &= dupCreate395.Contains("已存在同名技能") && dupCreate395.Contains("（项目技能）")
                && dupCreate395.Contains("edit_skill") && !dupCreate395.Contains("只读");
            var editShared395 = plugin395.EditSkill("shared-skill", "# 可写版改\n");
            okPrecedence395 &= editShared395 == "技能已更新: shared-skill"
                && File.ReadAllText(sharedWritable395).Contains("可写版改")
                && File.ReadAllText(Path.Combine(assetSkills395, "shared-skill", "SKILL.md")).Contains("资产版内容");
            var deleteShared395 = plugin395.DeleteSkill("shared-skill");
            okPrecedence395 &= deleteShared395 == "技能已删除: shared-skill"
                && !Directory.Exists(Path.Combine(writable395, "shared-skill"))
                && File.Exists(Path.Combine(assetSkills395, "shared-skill", "SKILL.md"))
                && ReadSkillList(plugin395).Single(x => x.Name == "shared-skill").Description == "资产版";
            Console.WriteLine($"  优先级 可写项目 > 资产（只动可写那份）: {(okPrecedence395 ? "OK" : "FAIL")}");
            if (!okPrecedence395) Console.WriteLine($"    src={sharedInfo395.Source}/{sharedInfo395.Description} dup={dupCreate395} / edit={editShared395} / delete={deleteShared395}");

            // ⑤ 未设置可写根（或设为与资产根相同）时回退到构造参数 skillsRoot
            var fallbackPlugin395 = new SkillRegistryPlugin(assetSkills395, proj395);
            var fallbackCreate395 = fallbackPlugin395.CreateSkill("fallback-skill", "回退", "# 回退\n");
            fallbackPlugin395.SetProjectWritableRoot(assetSkills395);   // 同根 → 视为未设置
            var fallbackCreate2_395 = fallbackPlugin395.CreateSkill("fallback-skill-2", "回退", "# 回退\n");
            var okFallback395 = fallbackCreate395 == "技能创建成功: fallback-skill"
                && fallbackCreate2_395 == "技能创建成功: fallback-skill-2"
                && File.Exists(Path.Combine(assetSkills395, "fallback-skill", "SKILL.md"))
                && File.Exists(Path.Combine(assetSkills395, "fallback-skill-2", "SKILL.md"));
            Console.WriteLine($"  未设置可写根时回退资产根: {(okFallback395 ? "OK" : "FAIL")}");

            // ⑥ AgentService 路径 helper 与技能签名（扫 .claude/skills + .skagent/Skills）
            var sigProj395 = Path.Combine(dir395, "sig-project");
            var sigRoots395 = AgentService.ProjectSignatureRoots(sigProj395).ToList();
            var okHelper395 = AgentService.ProjectWritableSkillRoot(sigProj395) == Path.Combine(sigProj395, ".skagent", "Skills")
                && AgentService.ProjectWritableSkillRoot("") == ""
                && sigRoots395.Contains(Path.Combine(sigProj395, ".claude", "skills"))
                && sigRoots395.Contains(Path.Combine(sigProj395, ".skagent", "Skills"))
                && AgentService.SkillSignatureOf(sigProj395) == "";
            WriteE2EFile(Path.Combine(sigProj395, ".skagent", "Skills", "a", "SKILL.md"), "---\nname: a\ndescription: x\n---\n\n# a\n");
            var sigAfterWritable395 = AgentService.SkillSignatureOf(sigProj395);
            okHelper395 &= sigAfterWritable395.Contains(Path.Combine(sigProj395, ".skagent", "Skills"))
                && sigAfterWritable395.Contains("|1|");
            WriteE2EFile(Path.Combine(sigProj395, ".claude", "skills", "cat", "b.md"), "---\nname: b\ndescription: y\n---\n\n# b\n");
            var sigAfterClaude395 = AgentService.SkillSignatureOf(sigProj395);
            okHelper395 &= sigAfterClaude395 != sigAfterWritable395
                && sigAfterClaude395.Contains(Path.Combine(sigProj395, ".claude", "skills"))
                && sigAfterClaude395.Contains(Path.Combine(sigProj395, ".skagent", "Skills"));
            Console.WriteLine($"  路径 helper 与签名扫两个项目根: {(okHelper395 ? "OK" : "FAIL")}");

            var ok395 = okCreate395 && okEdit395 && okDelete395 && okSources395 && okReadonly395
                && okPrecedence395 && okFallback395 && okHelper395;
            Console.WriteLine($"  【测试 3.395】{(ok395 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir395, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.396 扁平技能枚举剪枝 + 多行 description
    // -----------------------------------------------------------------
    static void TestFlatSkillPruningAndMultilineDescription396()
    {
        Console.WriteLine("【测试 3.396】扁平枚举跳过技能目录里的资源 .md + frontmatter 多行 description 四处同口径");

        var dir396 = Path.Combine(Path.GetTempPath(), "skagent-e2e-396-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var assetSkills396 = Path.Combine(dir396, "asset-skills");
            var proj396 = Path.Combine(dir396, "project");
            var claudeSkills396 = Path.Combine(proj396, ".claude", "skills");

            WriteE2EFile(Path.Combine(claudeSkills396, "backend", "demo.md"),
                "---\nname: demo\ndescription: 扁平技能\n---\n\n# 演示\n");
            // 目录布局技能：description 是 YAML 折叠多行（> -），内部资源 .md 不能被当成技能
            WriteE2EFile(Path.Combine(claudeSkills396, "code-review", "SKILL.md"),
                "---\nname: code-review\ndescription: >-\n  审查改动\n  并给建议\n---\n\n# code-review\n\n见 references/guide.md\n");
            WriteE2EFile(Path.Combine(claudeSkills396, "code-review", "references", "guide.md"),
                "---\nname: guide\ndescription: 资源文件\n---\n\n# guide\n");
            WriteE2EFile(Path.Combine(claudeSkills396, "code-review", "scripts", "helper.md"),
                "---\nname: helper\ndescription: 脚本说明\n---\n\n# helper\n");
            // 字面量块（|）与缩进续行
            WriteE2EFile(Path.Combine(claudeSkills396, "literal-skill", "SKILL.md"),
                "---\nname: literal-skill\ndescription: |\n  第一行\n  第二行\n---\n\n# literal\n");
            WriteE2EFile(Path.Combine(claudeSkills396, "cont-skill", "SKILL.md"),
                "---\nname: cont-skill\ndescription: 前缀\n  续行\n---\n\n# cont\n");

            var plugin396 = new SkillRegistryPlugin(assetSkills396, proj396);
            plugin396.SetProjectExtraRoots([claudeSkills396]);

            // ① 只列出真正的技能；技能目录里的 references/guide.md、scripts/helper.md 不是技能
            var items396 = ReadSkillList(plugin396);
            var names396 = items396.Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var okPruneList396 = names396.SequenceEqual(["code-review", "cont-skill", "demo", "literal-skill"]);
            Console.WriteLine($"  资源 .md 不列成技能: {(okPruneList396 ? "OK" : "FAIL")}");
            if (!okPruneList396) Console.WriteLine($"    names={string.Join(",", names396)}");

            // ② 查找同样跳过：read_skill(guide) 不能读到资源文件
            var okPruneRead396 = plugin396.ReadSkill("guide") == "技能不存在"
                && plugin396.ReadSkill("helper") == "技能不存在"
                && plugin396.ReadSkill("code-review").Contains("references/guide.md");
            Console.WriteLine($"  查找跳过技能目录内资源: {(okPruneRead396 ? "OK" : "FAIL")}");

            // ③ CollectFlatSkillFiles 直接断言：只收到扁平文件 demo.md
            var collected396 = new List<string>();
            SkillRegistryPlugin.CollectFlatSkillFiles(claudeSkills396, collected396);
            var okCollect396 = collected396.Count == 1
                && Path.GetFileName(collected396[0]) == "demo.md";
            Console.WriteLine($"  扁平收集只含扁平布局文件: {(okCollect396 ? "OK" : "FAIL")}");

            // ④ 多行 description：> - 折叠成一行、| 保留换行、缩进续行折叠
            var desc396 = items396.ToDictionary(x => x.Name, x => x.Description);
            var okDesc396 = desc396["demo"] == "扁平技能"
                && desc396["code-review"] == "审查改动 并给建议"
                && desc396["literal-skill"] == "第一行\n第二行"
                && desc396["cont-skill"] == "前缀 续行";
            Console.WriteLine($"  多行 description（>- / | / 续行）: {(okDesc396 ? "OK" : "FAIL")}");
            if (!okDesc396) Console.WriteLine($"    {string.Join(" | ", desc396.Select(kv => $"{kv.Key}=[{kv.Value.Replace("\n", "\\n")}]"))}");

            // ⑤ 命令 / 子代理 / 输出风格同口径读取折叠 description；单行带引号照旧
            var md396 = "---\nname: review-flow\ndescription: >-\n  检查改动\n  并给建议\n---\n\n正文\n";
            var cmd396 = CustomCommandStore.Parse(Path.Combine(dir396, "cmd", "review-flow.md"), md396);
            var agent396 = AgentDefinitionStore.Parse(Path.Combine(dir396, "agents", "reviewer-x.md"),
                "---\nname: reviewer-x\ndescription: >-\n  代码审查\n  子代理\n---\n\n系统提示\n");
            var style396 = OutputStyleStore.Parse(Path.Combine(dir396, "styles", "concise-x.md"),
                "---\nname: concise-x\ndescription: >-\n  精简风格\n  说明\n---\n\n正文\n");
            var okParsers396 = cmd396 is not null && cmd396.Description == "检查改动 并给建议" && cmd396.Body == "正文"
                && agent396 is not null && agent396.Description == "代码审查 子代理"
                && style396 is not null && style396.Description == "精简风格 说明"
                && CustomCommandStore.ReadFrontmatterField("---\ndescription: \"带: 冒号 的简介\"\n---\n正文", "description") == "带: 冒号 的简介"
                && CustomCommandStore.ReadFrontmatterField("---\ndescription: >-\n  甲\n  乙\n---\n正文", "description") == "甲 乙";
            Console.WriteLine($"  命令/子代理/输出风格同口径: {(okParsers396 ? "OK" : "FAIL")}");

            // ⑥ ComponentInventory 对多行 description 也判正常（不再报「缺 description」）
            var inv396 = ComponentInventory.Build(new InventoryContext(
                assetSkills396, [], "", "", "", [], [], [], [], null, [claudeSkills396], null));
            var invSkills396 = inv396.Where(i => i.Kind == ComponentKind.Skill).ToList();
            var okInventory396 = invSkills396.Count == 4
                && invSkills396.All(i => i.Status == ComponentStatus.Ok)
                && !invSkills396.Any(i => i.Name is "guide" or "helper");
            Console.WriteLine($"  清单体检与列表同口径: {(okInventory396 ? "OK" : "FAIL")}");
            if (!okInventory396)
                Console.WriteLine($"    {string.Join(" | ", invSkills396.Select(i => $"{i.Name}:{i.Status}:{i.Detail}"))}");

            var ok396 = okPruneList396 && okPruneRead396 && okCollect396 && okDesc396 && okParsers396 && okInventory396;
            Console.WriteLine($"  【测试 3.396】{(ok396 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir396, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.397 用户级技能根（~/.claude/skills）与路径解析
    // -----------------------------------------------------------------
    static void TestUserLevelSkillRoot397()
    {
        Console.WriteLine("【测试 3.397】用户级技能根：只读来源标注、优先级低于项目 .claude、路径解析（显式参数优先）");

        var dir397 = Path.Combine(Path.GetTempPath(), "skagent-e2e-397-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var assetSkills397 = Path.Combine(dir397, "asset-skills");
            var pluginSkills397 = Path.Combine(dir397, "plugin-skills");
            var proj397 = Path.Combine(dir397, "project");
            var claudeSkills397 = Path.Combine(proj397, ".claude", "skills");
            var userSkills397 = Path.Combine(dir397, "user-skills");

            WriteE2EFile(Path.Combine(userSkills397, "misc", "user-skill.md"),
                "---\nname: user-skill\ndescription: 用户扁平技能\n---\n\n# 用户技能内容\n");
            WriteE2EFile(Path.Combine(userSkills397, "user-dir", "SKILL.md"),
                "---\nname: user-dir\ndescription: 用户目录技能\n---\n\n# 用户目录内容\n");
            WriteE2EFile(Path.Combine(userSkills397, "shared", "SKILL.md"),
                "---\nname: shared\ndescription: 用户版\n---\n\n# 用户版内容\n");
            WriteE2EFile(Path.Combine(pluginSkills397, "shared", "SKILL.md"),
                "---\nname: shared\ndescription: 插件版\n---\n\n# 插件版内容\n");
            WriteE2EFile(Path.Combine(pluginSkills397, "plugin-only", "SKILL.md"),
                "---\nname: plugin-only\ndescription: 插件技能\n---\n\n# 插件技能\n");
            WriteE2EFile(Path.Combine(userSkills397, "cat", "clash.md"),
                "---\nname: clash\ndescription: 用户版 clash\n---\n\n# 用户 clash\n");
            WriteE2EFile(Path.Combine(claudeSkills397, "cat", "clash.md"),
                "---\nname: clash\ndescription: 项目版 clash\n---\n\n# 项目 clash\n");

            var plugin397 = new SkillRegistryPlugin(assetSkills397, proj397, [pluginSkills397]);
            plugin397.SetProjectExtraRoots([claudeSkills397]);
            plugin397.SetUserExtraRoots([userSkills397]);

            // ① 列举：来源标注 + 优先级（.claude > 用户级 > 插件）
            var items397 = ReadSkillList(plugin397);
            var okList397 = items397.Count == 5
                && items397.Single(x => x.Name == "user-skill").Source == "用户（~/.claude）"
                && items397.Single(x => x.Name == "user-dir").Source == "用户（~/.claude）"
                && items397.Single(x => x.Name == "shared").Description == "用户版"
                && items397.Single(x => x.Name == "shared").Source == "用户（~/.claude）"
                && items397.Single(x => x.Name == "plugin-only").Source == "插件"
                && items397.Single(x => x.Name == "clash").Description == "项目版 clash"
                && items397.Single(x => x.Name == "clash").Source == "项目（.claude）";
            Console.WriteLine($"  来源与优先级（项目 .claude > 用户级 > 插件）: {(okList397 ? "OK" : "FAIL")}");
            if (!okList397) Console.WriteLine($"    list={string.Join(" | ", items397.Select(x => $"{x.Name}:{x.Source}:{x.Description}"))}");

            // ② 可读、只读（编辑/删除/同名创建都说明来自用户级）
            var readUser397 = plugin397.ReadSkill("user-skill");
            var editUser397 = plugin397.EditSkill("user-skill", "# 改");
            var deleteUser397 = plugin397.DeleteSkill("user-dir");
            var createDupUser397 = plugin397.CreateSkill("user-skill", "x", "# x");
            var okReadonly397 = readUser397.Contains("用户技能内容")
                && editUser397.Contains("来自用户（~/.claude）（只读）")
                && deleteUser397.Contains("来自用户（~/.claude）（只读）")
                && createDupUser397.Contains("来自用户（~/.claude），只读")
                && File.ReadAllText(Path.Combine(userSkills397, "misc", "user-skill.md")).Contains("用户技能内容")
                && Directory.Exists(Path.Combine(userSkills397, "user-dir"));
            Console.WriteLine($"  只读来源文案与不越权写: {(okReadonly397 ? "OK" : "FAIL")}");
            if (!okReadonly397) Console.WriteLine($"    edit={editUser397} / delete={deleteUser397} / dup={createDupUser397}");

            // ③ 与资产根相同路径被规范化跳过（资产技能来源仍是「项目」）
            var sameRootPlugin397 = new SkillRegistryPlugin(assetSkills397, proj397);
            sameRootPlugin397.SetUserExtraRoots([assetSkills397]);
            WriteE2EFile(Path.Combine(assetSkills397, "asset-only", "SKILL.md"),
                "---\nname: asset-only\ndescription: 资产技能\n---\n\n# 资产\n");
            var okSkipSameRoot397 = ReadSkillList(sameRootPlugin397)
                .Single(x => x.Name == "asset-only").Source == "项目";
            Console.WriteLine($"  与资产根同路径被跳过: {(okSkipSameRoot397 ? "OK" : "FAIL")}");

            // ④ 路径解析：显式 claudeConfigDir > 显式 userHome（压低环境变量）> 系统主目录
            var okResolve397 = SettingsLayers.ResolveUserSkillsDir("/home/u")
                    == Path.Combine("/home/u", ".claude", "skills")
                && SettingsLayers.ResolveUserSkillsDir(claudeConfigDir: "/cfg")
                    == Path.Combine("/cfg", "skills")
                && SettingsLayers.ResolveUserSkillsDir("/home/u", "/cfg")
                    == Path.Combine("/cfg", "skills");
            Console.WriteLine($"  ResolveUserSkillsDir（显式参数优先）: {(okResolve397 ? "OK" : "FAIL")}");
            if (!okResolve397)
                Console.WriteLine($"    {SettingsLayers.ResolveUserSkillsDir("/home/u")} | {SettingsLayers.ResolveUserSkillsDir(claudeConfigDir: "/cfg")} | {SettingsLayers.ResolveUserSkillsDir("/home/u", "/cfg")}");

            var ok397 = okList397 && okReadonly397 && okSkipSameRoot397 && okResolve397;
            Console.WriteLine($"  【测试 3.397】{(ok397 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir397, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.398 技能变更工具判定与结果文本口径
    // -----------------------------------------------------------------
    static void TestSkillMutationRefreshHelpers398()
    {
        Console.WriteLine("【测试 3.398】技能变更工具判定（create/edit/delete/generate）+ 成功/失败结果口径");

        var okMutation398 = AgentService.IsSkillMutationTool("create_skill")
            && AgentService.IsSkillMutationTool("edit_skill")
            && AgentService.IsSkillMutationTool("delete_skill")
            && AgentService.IsSkillMutationTool("generate_skill_from_project")
            && AgentService.IsSkillMutationTool("SkillRegistryPlugin.edit_skill")
            && AgentService.IsSkillMutationTool(" SkillRegistryPlugin.create_skill ")
            && AgentService.IsSkillMutationTool("SkillRegistryPlugin.generate_skill_from_project")
            && !AgentService.IsSkillMutationTool("list_skills")
            && !AgentService.IsSkillMutationTool("read_skill")
            && !AgentService.IsSkillMutationTool("run_command")
            && !AgentService.IsSkillMutationTool("edit_file")
            && !AgentService.IsSkillMutationTool(null)
            && !AgentService.IsSkillMutationTool("");
        Console.WriteLine($"  变更工具判定: {(okMutation398 ? "OK" : "FAIL")}");

        var callCreate398 = new FunctionCallContent("create_skill");
        var callEdit398 = new FunctionCallContent("edit_skill", "SkillRegistryPlugin");
        var callDelete398 = new FunctionCallContent("delete_skill");
        var callGen398 = new FunctionCallContent("generate_skill_from_project");

        var okSuccessNotFailure398 = !ToolFailure.IsFailure(callCreate398, "技能创建成功: x")
            && !ToolFailure.IsFailure(callEdit398, "技能已更新: x")
            && !ToolFailure.IsFailure(callDelete398, "技能已删除: x")
            && !ToolFailure.IsFailure("create_skill", "技能创建成功: x");
        Console.WriteLine($"  成功文案不算失败: {(okSuccessNotFailure398 ? "OK" : "FAIL")}");

        var okFailures398 = ToolFailure.IsFailure(callCreate398, "技能创建失败：已存在同名技能 “x”（来自项目（.claude），只读），请换一个名字；如需维护请直接修改该目录下的 SKILL.md")
            && ToolFailure.IsFailure(callCreate398, "技能创建失败：已存在同名技能 “x”（项目技能），请换一个名字或用 edit_skill 修改")
            && ToolFailure.IsFailure(callCreate398, "技能创建失败：名称非法（仅允许小写字母、数字、连字符、下划线）")
            && ToolFailure.IsFailure(callEdit398, "技能编辑失败：技能 “x” 来自用户（~/.claude）（只读），请直接修改该目录下的 SKILL.md 或用 create_skill 在项目技能目录新建")
            && ToolFailure.IsFailure(callEdit398, "技能编辑失败：内容为空")
            && ToolFailure.IsFailure(callEdit398, "技能不存在: x")
            && ToolFailure.IsFailure(callEdit398, "技能不存在（名称非法）")
            && ToolFailure.IsFailure(callDelete398, "技能删除失败：技能 “x” 来自插件（只读），请在对应目录中删除它")
            && ToolFailure.IsFailure(callDelete398, "技能删除失败：访问被拒绝")
            && ToolFailure.IsFailure(callGen398, "技能生成失败：名称非法（仅允许小写字母、数字、连字符、下划线）");
        Console.WriteLine($"  失败文案全部登记: {(okFailures398 ? "OK" : "FAIL")}");

        // 技能工具的成功结果在 Judge 里是 Unknown（没有专门的验证类成功行）——
        // 所以「调用后刷新技能清单」必须用 !IsFailure 判定，这里钉住这个口径。
        var okJudge398 = ToolFailure.Judge(callCreate398, "技能创建成功: x") == ToolFailure.ToolOutcome.Unknown
            && ToolFailure.Judge(callEdit398, "技能已更新: x") == ToolFailure.ToolOutcome.Unknown
            && ToolFailure.Judge(callDelete398, "技能已删除: x") == ToolFailure.ToolOutcome.Unknown
            && ToolFailure.Judge(callCreate398, "技能创建失败：已存在同名技能 “x”") == ToolFailure.ToolOutcome.Failure;
        Console.WriteLine($"  Judge 口径（成功 Unknown / 失败 Failure）: {(okJudge398 ? "OK" : "FAIL")}");

        var ok398 = okMutation398 && okSuccessNotFailure398 && okFailures398 && okJudge398;
        Console.WriteLine($"  【测试 3.398】{(ok398 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.399 ComponentInventory 技能体检接入新根（兼容旧 9 参构造）
    // -----------------------------------------------------------------
    static void TestComponentInventorySkillRoots399()
    {
        Console.WriteLine("【测试 3.399】组件清单技能体检：项目可写根 / .claude / 用户级 / 插件，遮蔽与坏目录，旧构造兼容");

        var dir399 = Path.Combine(Path.GetTempPath(), "skagent-e2e-399-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var skillsRoot399 = Path.Combine(dir399, "asset-skills");
            var writable399 = Path.Combine(dir399, "project", ".skagent", "Skills");
            var claudeSkills399 = Path.Combine(dir399, "project", ".claude", "skills");
            var userSkills399 = Path.Combine(dir399, "user-skills");
            var pluginSkills399 = Path.Combine(dir399, "plugin-skills");

            WriteE2EFile(Path.Combine(skillsRoot399, "asset-skill", "SKILL.md"),
                "---\nname: asset-skill\ndescription: 资产技能\n---\n\n# 资产\n");
            WriteE2EFile(Path.Combine(skillsRoot399, "broken-dir", "readme.txt"), "no skill here\n");
            WriteE2EFile(Path.Combine(skillsRoot399, "nos-desc", "SKILL.md"), "---\nname: nos-desc\n---\n\n正文没有标题也没有描述\n");

            WriteE2EFile(Path.Combine(writable399, "writable-skill", "SKILL.md"),
                "---\nname: writable-skill\ndescription: 可写技能\n---\n\n# 可写\n");
            WriteE2EFile(Path.Combine(writable399, "shadow", "SKILL.md"),
                "---\nname: shadow\ndescription: 可写版 shadow\n---\n\n# shadow\n");
            WriteE2EFile(Path.Combine(writable399, "writable-broken", "note.txt"), "x\n");

            WriteE2EFile(Path.Combine(claudeSkills399, "cat", "claude-skill.md"),
                "---\nname: claude-skill\ndescription: >-\n  折叠简介\n  第二行\n---\n\n# claude\n");
            WriteE2EFile(Path.Combine(claudeSkills399, "claude-dir", "SKILL.md"),
                "---\nname: claude-dir\ndescription: 目录布局\n---\n\n# dir\n");
            WriteE2EFile(Path.Combine(claudeSkills399, "claude-dir", "references", "guide.md"),
                "---\nname: guide\ndescription: 资源\n---\n\n# guide\n");
            WriteE2EFile(Path.Combine(claudeSkills399, "cat", "shadow.md"),
                "---\nname: shadow\ndescription: claude 版 shadow\n---\n\n# shadow\n");

            WriteE2EFile(Path.Combine(userSkills399, "misc", "user-skill.md"),
                "---\nname: user-skill\ndescription: 用户技能\n---\n\n# user\n");
            WriteE2EFile(Path.Combine(userSkills399, "cat", "asset-skill.md"),
                "---\nname: asset-skill\ndescription: 用户目录里的同名\n---\n\n# dup\n");

            WriteE2EFile(Path.Combine(pluginSkills399, "p", "plugin-skill.md"),
                "---\nname: plugin-skill\ndescription: 插件技能\n---\n\n# plugin\n");

            var ctx399 = new InventoryContext(
                skillsRoot399, [pluginSkills399], "", "", "", [], [], [], [],
                writable399, [claudeSkills399], [userSkills399]);
            var items399 = ComponentInventory.Build(ctx399);
            var skills399 = items399.Where(i => i.Kind == ComponentKind.Skill).ToList();

            // ① 各根来源与状态
            var okRoots399 = skills399.Any(i => i.Name == "writable-skill" && i.Source == "项目" && i.Status == ComponentStatus.Ok)
                && skills399.Any(i => i.Name == "asset-skill" && i.Source == "项目" && i.Status == ComponentStatus.Ok)
                && skills399.Any(i => i.Name == "claude-skill" && i.Source == "项目（.claude）" && i.Status == ComponentStatus.Ok)
                && skills399.Any(i => i.Name == "claude-dir" && i.Source == "项目（.claude）" && i.Status == ComponentStatus.Ok)
                && skills399.Any(i => i.Name == "user-skill" && i.Source == "用户（~/.claude）" && i.Status == ComponentStatus.Ok)
                && skills399.Any(i => i.Name == "plugin-skill" && i.Source == "插件" && i.Status == ComponentStatus.Ok);
            Console.WriteLine($"  四类根来源与正常状态: {(okRoots399 ? "OK" : "FAIL")}");
            if (!okRoots399) Console.WriteLine($"    {string.Join(" | ", skills399.Select(i => $"{i.Name}:{i.Source}:{i.Status}:{i.Detail}"))}");

            // ② 遮蔽：同名后出现的标 Warning 并指明先出现的来源；技能目录里的资源 .md 不列出
            var shadowItems399 = skills399.Where(i => i.Name == "shadow").ToList();
            var dupAssetItems399 = skills399.Where(i => i.Name == "asset-skill").ToList();
            var okShadow399 = shadowItems399.Count == 2
                && shadowItems399.Any(i => i.Source == "项目" && i.Status == ComponentStatus.Ok)
                && shadowItems399.Any(i => i.Source == "项目（.claude）" && i.Status == ComponentStatus.Warning
                    && i.Detail.Contains("同名技能已存在于项目，本条被遮蔽"))
                && dupAssetItems399.Count == 2
                && dupAssetItems399.Any(i => i.Source == "用户（~/.claude）" && i.Status == ComponentStatus.Warning
                    && i.Detail.Contains("同名技能已存在于项目，本条被遮蔽"))
                && !skills399.Any(i => i.Name == "guide");
            Console.WriteLine($"  遮蔽告警 + 资源 .md 不列出: {(okShadow399 ? "OK" : "FAIL")}");

            // ③ 坏目录：只认目录布局的根里缺 SKILL.md 报 Broken；缺 description 报 Warning
            var okBroken399 = skills399.Any(i => i.Name == "broken-dir" && i.Source == "项目"
                    && i.Status == ComponentStatus.Broken && i.Detail.Contains("目录缺 SKILL.md，加载时被跳过"))
                && skills399.Any(i => i.Name == "writable-broken" && i.Source == "项目"
                    && i.Status == ComponentStatus.Broken && i.Detail.Contains("目录缺 SKILL.md，加载时被跳过"))
                && skills399.Any(i => i.Name == "nos-desc" && i.Source == "项目"
                    && i.Status == ComponentStatus.Warning && i.Detail.Contains("缺 description"));
            Console.WriteLine($"  坏目录 Broken / 缺描述 Warning: {(okBroken399 ? "OK" : "FAIL")}");

            // ④ 格式与摘要
            var formatted399 = ComponentInventory.Format(items399, includeOk: true);
            var summary399 = ComponentInventory.Summarize(items399);
            var okFormat399 = formatted399.Contains("writable-skill")
                && formatted399.Contains("用户（~/.claude）")
                && summary399.Contains("技能 12")
                && summary399.Contains("正常 7 / 注意 3 / 异常 2");
            Console.WriteLine($"  清单格式化与摘要: {(okFormat399 ? "OK" : "FAIL")}");
            if (!okFormat399) Console.WriteLine($"    summary={summary399}\n    format={formatted399.ReplaceLineEndings(" | ")}");

            // ⑤ 旧 9 参构造兼容（不传新根时只体检资产根），空上下文照旧
            var oldCtx399 = new InventoryContext(skillsRoot399, [], "", "", "", [], [], [], []);
            var oldSkills399 = ComponentInventory.Build(oldCtx399).Where(i => i.Kind == ComponentKind.Skill).ToList();
            var okCompat399 = oldSkills399.Count == 3
                && oldSkills399.Any(i => i.Name == "asset-skill" && i.Status == ComponentStatus.Ok)
                && !oldSkills399.Any(i => i.Name is "writable-skill" or "claude-skill" or "user-skill")
                && ComponentInventory.Build(InventoryContext.Empty).Count == 0
                && ComponentInventory.Summarize([]) == "没有任何组件｜正常 0 / 注意 0 / 异常 0";
            Console.WriteLine($"  旧 9 参构造与空上下文兼容: {(okCompat399 ? "OK" : "FAIL")}");

            // ⑥ /pm install 技能落点用项目可写根（TargetPath 走 InstallPaths.SkillsRoot）
            var projPm399 = Path.Combine(dir399, "pm-project");
            var pmPaths399 = new InstallPaths(
                projPm399,
                AgentService.ProjectWritableSkillRoot(projPm399),
                Path.Combine(projPm399, ".skagent", "Plugins"),
                Path.Combine(projPm399, ".skagent", "plugins.json"),
                Path.Combine(projPm399, ".skagent", "Tool"),
                Path.Combine(projPm399, ".skagent", "mcp"),
                Path.Combine(projPm399, ".skagent", "components.lock"));
            var pkg399 = new PackageEntry("demo-pm", PackageType.Skill, "1.0.0",
                "https://example.com/demo.zip", "", "示例技能", ["demo"], "本地",
                null, [], null, new Dictionary<string, string>(), null);
            var target399 = PackageInstaller.TargetPath(pkg399, pmPaths399);
            var okPmTarget399 = target399 == Path.Combine(projPm399, ".skagent", "Skills", "demo-pm");
            Console.WriteLine($"  /pm 技能落点 = 项目可写根: {(okPmTarget399 ? "OK" : "FAIL")}");
            if (!okPmTarget399) Console.WriteLine($"    target={target399}");

            var ok399 = okRoots399 && okShadow399 && okBroken399 && okFormat399 && okCompat399 && okPmTarget399;
            Console.WriteLine($"  【测试 3.399】{(ok399 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir399, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.400 Claude Code 自动记忆兼容（memory/MEMORY.md）
    // -----------------------------------------------------------------
    static void TestClaudeAutoMemoryCompat400()
    {
        Console.WriteLine("【测试 3.400】Claude Code 自动记忆：项目键 + memory/MEMORY.md 注入（位于子目录之后、用户级之前）");

        var okKey400 = MemoryStore.ClaudeProjectKey(@"E:\work\2026\demo") == "E--work-2026-demo"
            && MemoryStore.ClaudeProjectKey("/a/b c/d_e") == "-a-b-c-d-e"
            && MemoryStore.ClaudeProjectKey("C:\\") == "C--"
            && MemoryStore.ClaudeAutoMemoryPath("") == ""
            && MemoryStore.ClaudeAutoMemoryPath("   ") == "";
        Console.WriteLine($"  项目键与空工作目录: {(okKey400 ? "OK" : "FAIL")}");

        var dir400 = Path.Combine(Path.GetTempPath(), "skagent-e2e-400-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var proj400 = Path.Combine(dir400, "project");
            var cfgDir400 = Path.Combine(dir400, "claude-config");
            var userMem400 = Path.Combine(dir400, "user-memory", "CLAUDE.md");
            var fullProj400 = Path.GetFullPath(proj400).TrimEnd('\\', '/');
            var expectedAuto400 = Path.Combine(cfgDir400, "projects", MemoryStore.ClaudeProjectKey(fullProj400), "memory", "MEMORY.md");

            // ① 路径解析：显式 claudeConfigDir 优先（本机也设了 CLAUDE_CONFIG_DIR，正好验证显式值不被环境变量抢走）
            var autoPath400 = MemoryStore.ClaudeAutoMemoryPath(proj400, cfgDir400);
            var okPath400 = autoPath400 == expectedAuto400
                && MemoryStore.ClaudeAutoMemoryPath(proj400 + Path.DirectorySeparatorChar, cfgDir400) == expectedAuto400
                && autoPath400.Contains(Path.Combine("projects", MemoryStore.ClaudeProjectKey(fullProj400), "memory"))
                && autoPath400.EndsWith(Path.Combine("memory", "MEMORY.md"));
            Console.WriteLine($"  自动记忆路径解析: {(okPath400 ? "OK" : "FAIL")}");
            if (!okPath400) Console.WriteLine($"    got={autoPath400}\n    exp={expectedAuto400}");

            WriteE2EFile(Path.Combine(proj400, "CLAUDE.md"), "root-marker400\n");
            WriteE2EFile(userMem400, "user-marker400\n");

            // ② 文件不存在时不加入（不报错、不占位）
            var kindsNoAuto400 = MemoryStore.Enumerate(proj400, maxAncestors: 0, userMemoryPath: userMem400,
                claudeAutoMemoryPath: expectedAuto400).Select(e => e.Kind).ToList();
            var okMissing400 = kindsNoAuto400.SequenceEqual(["root", "user"]);
            Console.WriteLine($"  自动记忆不存在时不加入: {(okMissing400 ? "OK" : "FAIL")}");
            if (!okMissing400) Console.WriteLine($"    kinds={string.Join(",", kindsNoAuto400)}");

            WriteE2EFile(expectedAuto400, "# 自动记忆\n- auto-marker400\n");

            // ③ 顺序：子目录之后、用户级之前；来源标签清晰
            var entries400 = MemoryStore.Enumerate(proj400, maxAncestors: 0, userMemoryPath: userMem400,
                claudeAutoMemoryPath: expectedAuto400);
            var autoEntry400 = entries400.FirstOrDefault(e => e.Kind == "claude-memory");
            var okOrder400 = entries400.Select(e => e.Kind).SequenceEqual(["root", "claude-memory", "user"])
                && autoEntry400 is not null
                && autoEntry400.Label.Contains("Claude Code 自动记忆")
                && autoEntry400.Path.Equals(Path.GetFullPath(expectedAuto400), StringComparison.OrdinalIgnoreCase)
                && entries400[^1].Kind == "user";
            Console.WriteLine($"  注入顺序与来源标签（root → claude-memory → user）: {(okOrder400 ? "OK" : "FAIL")}");
            if (!okOrder400) Console.WriteLine($"    kinds={string.Join(",", entries400.Select(e => e.Kind))} labels={string.Join(" | ", entries400.Select(e => e.Label))}");

            // ④ 不传 claudeAutoMemoryPath（默认 null）= 不读（既有调用方/测试确定性不变）
            var kindsDefault400 = MemoryStore.Enumerate(proj400, maxAncestors: 0, userMemoryPath: userMem400)
                .Select(e => e.Kind).ToList();
            var okDefaultOff400 = kindsDefault400.SequenceEqual(["root", "user"]);
            Console.WriteLine($"  默认不读自动记忆: {(okDefaultOff400 ? "OK" : "FAIL")}");

            // ⑤ 与其它路径重合时按全路径去重（不重复注入）
            var kindsDup400 = MemoryStore.Enumerate(proj400, maxAncestors: 0, userMemoryPath: userMem400,
                claudeAutoMemoryPath: userMem400).Select(e => e.Kind).ToList();
            var okDedup400 = kindsDup400.SequenceEqual(["root", "claude-memory"]);
            Console.WriteLine($"  全路径去重: {(okDedup400 ? "OK" : "FAIL")}");

            // ⑥ ReadProjectConventions：自动记忆正文进【项目约定】，摘要标明来源，且在用户级之前
            var (withAuto400, summaryWith400, _) = AgentService.ReadProjectConventions(
                proj400, 8000, maxAncestors: 0, userMemoryPath: userMem400, maxDescendantDepth: 0,
                claudeAutoMemoryPath: expectedAuto400);
            var (withoutAuto400, summaryWithout400, _) = AgentService.ReadProjectConventions(
                proj400, 8000, maxAncestors: 0, userMemoryPath: userMem400);
            var okConventions400 = withAuto400.Contains("root-marker400")
                && withAuto400.Contains("auto-marker400")
                && withAuto400.Contains("user-marker400")
                && withAuto400.IndexOf("auto-marker400", StringComparison.Ordinal)
                    < withAuto400.IndexOf("user-marker400", StringComparison.Ordinal)
                && summaryWith400.Contains("Claude Code 自动记忆")
                && !withoutAuto400.Contains("auto-marker400")
                && !summaryWithout400.Contains("Claude Code 自动记忆");
            Console.WriteLine($"  项目约定注入与摘要: {(okConventions400 ? "OK" : "FAIL")}");
            if (!okConventions400) Console.WriteLine($"    summary={summaryWith400}");

            var ok400 = okKey400 && okPath400 && okMissing400 && okOrder400
                && okDefaultOff400 && okDedup400 && okConventions400;
            Console.WriteLine($"  【测试 3.400】{(ok400 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir400, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    /// <summary>3.395+ 用例的写文件小工具：建目录 + 无 BOM UTF-8 写入。</summary>
    static void WriteE2EFile(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    /// <summary>解析 SkillRegistryPlugin.ListSkills() 的 JSON 为 (Name, Description, Source, Path) 列表。</summary>
    static List<(string Name, string Description, string Source, string Path)> ReadSkillList(SkillRegistryPlugin plugin)
    {
        using var doc = JsonDocument.Parse(plugin.ListSkills());
        return doc.RootElement.EnumerateArray()
            .Select(e => (
                Name: e.GetProperty("name").GetString() ?? "",
                Description: e.GetProperty("description").GetString() ?? "",
                Source: e.GetProperty("source").GetString() ?? "",
                Path: e.GetProperty("path").GetString() ?? ""))
            .ToList();
    }

    /// <summary>取 CommandPlugin 里 wait_command 的 timeoutMs 参数描述（3.372 校验文案与常量一致）。</summary>
    static string ToolContractCatalogDescription(string tool, string parameter)
    {
        var plugin = ToolPlugin.FromObject(
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CommandPlugin)),
            AgentService.ToolJsonOptions);
        if (!plugin.TryGetFunction(tool, out var fn)) return "";
        using var doc = JsonDocument.Parse(fn.ParametersSchema);
        return doc.RootElement.TryGetProperty("properties", out var props)
               && props.TryGetProperty(parameter, out var p)
               && p.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
            ? d.GetString() ?? ""
            : "";
    }
}
