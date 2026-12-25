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

// 离线用例：测试 3.131 – 3.45（由原 Program.cs 顶层语句原样搬入，执行顺序见 Program.cs）。
partial class Program
{
    static async Task Part02(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 3.131 等待后台命令（wait_command：结束即返回 / 退出码判定 / 超时不误判失败）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.131】等待后台命令（wait_command / BackgroundCommandRegistry.WaitAsync）");

            var waitRoot = Path.Combine(Path.GetTempPath(), "skagent-wait-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(waitRoot);
            var waitReg = new BackgroundCommandRegistry();
            var isWinWait = OperatingSystem.IsWindows();
            var sampleFile = Path.Combine(waitRoot, "sample.txt");
            File.WriteAllText(sampleFile, "hello\nworld\n");

            try
            {
                // ① 已结束的进程：立刻返回退出码 0 + 日志尾部
                var okCmd = isWinWait ? "echo alpha & echo beta" : "echo alpha; echo beta";
                var (ok1, msg1) = waitReg.Start(okCmd, waitRoot, waitRoot);
                var pid1 = ParsePid(msg1);
                var wait1 = ok1 && pid1 > 0
                    ? await waitReg.WaitAsync(pid1, 10000, 20, CancellationToken.None)
                    : "（未启动）";
                var okWaitDone = wait1.Contains("已结束", StringComparison.Ordinal)
                    && wait1.Contains("退出码: 0", StringComparison.Ordinal)
                    && wait1.Contains("alpha", StringComparison.Ordinal)
                    && wait1.Contains("beta", StringComparison.Ordinal);

                // ② 非零退出码：结果被判为工具失败（构建失败必须打 ✘，不能让模型拿坏产物往下走）
                var failCmd = isWinWait ? "exit /b 3" : "exit 3";
                var (_, msg2) = waitReg.Start(failCmd, waitRoot, waitRoot);
                var pid2 = ParsePid(msg2);
                var wait2 = pid2 > 0
                    ? await waitReg.WaitAsync(pid2, 10000, 20, CancellationToken.None)
                    : "";
                var okWaitFail = pid2 > 0
                    && wait2.Contains("退出码: 3", StringComparison.Ordinal)
                    && ToolFailure.IsFailure("wait_command", wait2);

                // ③ 筛选类命令退出码 1 是结果：标注掉，不算失败、也不给失败建议
                var filterCmd = isWinWait
                    ? $"findstr /i zzzznomatch \"{sampleFile}\""
                    : $"grep -i zzzznomatch \"{sampleFile}\"";
                var (_, msg3) = waitReg.Start(filterCmd, waitRoot, waitRoot);
                var pid3 = ParsePid(msg3);
                var wait3 = pid3 > 0
                    ? await waitReg.WaitAsync(pid3, 10000, 20, CancellationToken.None)
                    : "";
                var okWaitBenign = pid3 > 0
                    && wait3.Contains("退出码: 1", StringComparison.Ordinal)
                    && wait3.Contains("正常结果", StringComparison.Ordinal)
                    && !ToolFailure.IsFailure("wait_command", wait3);

                // ④ 仍在运行：短超时返回「仍在运行」+ 日志尾部，不算失败；随后可被 stop 掉
                var longCmdW = isWinWait ? "ping -n 60 127.0.0.1 > nul" : "sleep 60";
                var (_, msg4) = waitReg.Start(longCmdW, waitRoot, waitRoot);
                var pid4 = ParsePid(msg4);
                var wait4 = pid4 > 0
                    ? await waitReg.WaitAsync(pid4, 1200, 10, CancellationToken.None)
                    : "";
                var okWaitRunning = pid4 > 0
                    && wait4.Contains("仍在运行", StringComparison.Ordinal)
                    && wait4.Contains("wait_command", StringComparison.Ordinal)
                    && !ToolFailure.IsFailure("wait_command", wait4);
                if (pid4 > 0) waitReg.Stop(pid4);

                // ⑤ 未登记的 PID：可读提示（命中「未找到 PID 」失败前缀）
                var wait5 = await waitReg.WaitAsync(999999, 1000, 5, CancellationToken.None);
                var okWaitMissing = wait5.Contains("未找到 PID 999999", StringComparison.Ordinal)
                    && ToolFailure.IsFailure("wait_command", wait5);

                // ⑥ 判定纯函数：只认退出码 1，且只看管道最后一段；拿不准按失败
                var okWaitBenignRule =
                    ToolFailure.IsBenignBackgroundExit(1, "findstr /i foo bar.txt")
                    && ToolFailure.IsBenignBackgroundExit(1, "tasklist | grep python")
                    && ToolFailure.IsBenignBackgroundExit(1, "diff a.txt b.txt")
                    && !ToolFailure.IsBenignBackgroundExit(0, "findstr /i foo bar.txt")
                    && !ToolFailure.IsBenignBackgroundExit(2, "findstr /i foo bar.txt")
                    && !ToolFailure.IsBenignBackgroundExit(1, "build.bat")
                    && !ToolFailure.IsBenignBackgroundExit(1, "echo x && findstr foo bar.txt");

                // ⑦ 展示与契约：调用行显示 PID；安静（等多久都不打印内容，可动态计时）
                var callW = new FunctionCallContent("wait_command", "CommandPlugin", "c-w",
                    new ToolArguments { ["pid"] = 4242 });
                var okWaitDisplay = AgentService.FormatCallTarget(callW) == "等待后台命令 PID 4242"
                    && ToolContracts.IsQuiet("wait_command");

                // ⑧ 快速退出不丢信号：连跑 8 次都必须「已结束」（回归：并发 Process.WaitForExitAsync 会偶发漏掉
                //    退出事件，表现为「进程几毫秒前就退出了，等待却一直挂到超时」——实测 8 次里能复现 2 次）
                var okWaitFast = true;
                for (var k = 0; k < 8; k++)
                {
                    var fastCmd = isWinWait ? "exit /b 7" : "exit 7";
                    var (_, msgF) = waitReg.Start(fastCmd, waitRoot, waitRoot);
                    var pidF = ParsePid(msgF);
                    var waitF = pidF > 0
                        ? await waitReg.WaitAsync(pidF, 3000, 3, CancellationToken.None)
                        : "";
                    if (!waitF.Contains("已结束", StringComparison.Ordinal) ||
                        !waitF.Contains("退出码: 7", StringComparison.Ordinal))
                    {
                        okWaitFast = false;
                        break;
                    }
                }

                Console.WriteLine($"  结束即返回退出码与尾部: {(okWaitDone ? "OK" : "FAIL")}");
                Console.WriteLine($"  非零退出码计入失败: {(okWaitFail ? "OK" : "FAIL")}");
                Console.WriteLine($"  筛选类退出码 1 不算失败: {(okWaitBenign ? "OK" : "FAIL")}");
                Console.WriteLine($"  超时仍在运行不误判: {(okWaitRunning ? "OK" : "FAIL")}");
                Console.WriteLine($"  未知 PID 可读提示: {(okWaitMissing ? "OK" : "FAIL")}");
                Console.WriteLine($"  良性退出判定纯函数: {(okWaitBenignRule ? "OK" : "FAIL")}");
                Console.WriteLine($"  调用行展示与安静契约: {(okWaitDisplay ? "OK" : "FAIL")}");
                Console.WriteLine($"  快速退出不丢信号: {(okWaitFast ? "OK" : "FAIL")}");
                Console.WriteLine($"  【测试 3.131】{(okWaitDone && okWaitFail && okWaitBenign && okWaitRunning && okWaitMissing && okWaitBenignRule && okWaitDisplay && okWaitFast ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                waitReg.StopAll();
                try { Directory.Delete(waitRoot, recursive: true); } catch { /* 清理失败不影响测试结论 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.21 图片输入（ImageInput：路径识别 / 校验 / 占位替换）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.21】图片输入（ImageInput）");

            var imgRoot = Path.Combine(Path.GetTempPath(), "skagent-img-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(imgRoot);

            // 最小合法 PNG（1x1）：文件头用于校验，内容不必真的可渲染
            var pngBytes = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
            var shotPath = Path.Combine(imgRoot, "my shot.png");   // 含空格，必须带引号
            File.WriteAllBytes(shotPath, pngBytes);
            File.WriteAllBytes(Path.Combine(imgRoot, "small.png"), pngBytes);
            File.WriteAllBytes(Path.Combine(imgRoot, "a.png"), pngBytes);
            File.WriteAllBytes(Path.Combine(imgRoot, "b.png"), pngBytes);
            var fakePath = Path.Combine(imgRoot, "fake.png");
            File.WriteAllText(fakePath, "这不是图片");

            try
            {
                // 带引号（含空格）+ 相对路径
                var r1 = ImageInput.ExtractAndLoad($"看看这张图 \"{shotPath}\" 有什么问题", imgRoot);
                var okQuoted = r1.Images.Count == 1
                    && r1.Images[0].FileName == "my shot.png"
                    && r1.Images[0].MimeType == "image/png"
                    && r1.Text == $"看看这张图 [图片 1：{shotPath}] 有什么问题"
                    && r1.Images[0].Data.AsSpan(0, 8).SequenceEqual(pngBytes.AsSpan(0, 8))
                    && r1.Warnings.Count == 0;

                var r2 = ImageInput.ExtractAndLoad("描述 small.png", imgRoot);
                var okRelative = r2.Images.Count == 1
                    && r2.Images[0].FullPath == Path.GetFullPath(Path.Combine(imgRoot, "small.png"));

                // 不存在的带路径 → 提示且原文不动；裸文件名 → 当普通文本（可能是想生成的文件名）
                var r3 = ImageInput.ExtractAndLoad(@"看看 C:\no\such\pic.png 和 logo.png", imgRoot);
                var okMissing = r3.Images.Count == 0
                    && r3.Text.Contains("pic.png") && r3.Text.Contains("logo.png")
                    && r3.Warnings.Count == 1 && r3.Warnings[0].Contains("图片不存在");

                // 大小上限 / 内容与扩展名不符
                var r4 = ImageInput.ExtractAndLoad($"x small.png", imgRoot, maxBytes: 10);
                var r5 = ImageInput.ExtractAndLoad($"x {fakePath}", imgRoot);
                var okInvalid = r4.Images.Count == 0 && r4.Warnings.Any(w => w.Contains("过大"))
                    && r5.Images.Count == 0 && r5.Warnings.Any(w => w.Contains("不符"));

                // 数量上限 + 同一文件去重 + 非图片扩展名/URL 不动
                var r6 = ImageInput.ExtractAndLoad(
                    $"{Path.Combine(imgRoot, "a.png")} {Path.Combine(imgRoot, "b.png")}", imgRoot, maxImages: 1);
                var r7 = ImageInput.ExtractAndLoad($"\"{shotPath}\" 和 \"{shotPath}\"", imgRoot);
                var r8 = ImageInput.ExtractAndLoad("https://example.com/a.png 以及 readme.txt", imgRoot);
                var okLimits = r6.Images.Count == 1 && r6.Warnings.Any(w => w.Contains("最多附加 1 张"))
                    && r7.Images.Count == 1
                    && r7.Text == $"[图片 1：{shotPath}] 和 [图片 1：{shotPath}]"
                    && r8.Images.Count == 0 && r8.Text == "https://example.com/a.png 以及 readme.txt";

                // 中文标点紧邻路径：标点不能被吞进路径，且要保留在文本里
                var r9 = ImageInput.ExtractAndLoad("这是什么颜色？small.png，谢谢！", imgRoot);
                var okPunct = r9.Images.Count == 1
                    && r9.Text == $"这是什么颜色？[图片 1：{Path.GetFullPath(Path.Combine(imgRoot, "small.png"))}]，谢谢！";

                // ImageContent 构造 + 摘要
                var okContent = r1.Images[0].ToImageContent() is { MimeType: "image/png" }
                    && ImageInput.Describe(r1.Images).Contains("my shot.png");

                Console.WriteLine($"  带引号/相对路径: {(okQuoted && okRelative ? "OK" : "FAIL")}");
                Console.WriteLine($"  不存在/裸文件名: {(okMissing ? "OK" : "FAIL")}");
                Console.WriteLine($"  大小/格式校验: {(okInvalid ? "OK" : "FAIL")}");
                Console.WriteLine($"  数量上限/去重/非图片: {(okLimits ? "OK" : "FAIL")}");
                Console.WriteLine($"  中文标点边界: {(okPunct ? "OK" : "FAIL")}");
                Console.WriteLine($"  ImageContent/摘要: {(okContent ? "OK" : "FAIL")}");
                Console.WriteLine($"  【测试 3.21】{(okQuoted && okRelative && okMissing && okInvalid && okLimits && okPunct && okContent ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(imgRoot, recursive: true); } catch { /* 清理失败不影响测试结论 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.22 编辑撤销（FileChangeJournal + FileSystemPlugin 记录）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.22】编辑撤销（FileChangeJournal）");

            var undoRoot = Path.Combine(Path.GetTempPath(), "skagent-undo-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(undoRoot);

            try
            {
                var journal = new FileChangeJournal();
                var fs = new FileSystemPlugin(undoRoot, approveChanges: false, journal: journal);

                // 1) 新建 → 撤销 = 删除文件
                fs.WriteFile("new.txt", "第一版");
                var createdExists = File.Exists(Path.Combine(undoRoot, "new.txt"));
                var undoCreate = journal.Undo(1);
                var okCreate = createdExists && undoCreate.Undone == 1
                    && !File.Exists(Path.Combine(undoRoot, "new.txt"));

                // 2) 写入/编辑/追加/删除 各记一条，按后进先出逐层还原
                File.WriteAllText(Path.Combine(undoRoot, "a.txt"), "line1\nline2\n", new System.Text.UTF8Encoding(false));
                fs.WriteFile("a.txt", "line1\nline2\nline3\n");
                fs.EditFile("a.txt", [new FileSystemPlugin.EditOperation { OldText = "line3", NewText = "LINE3" }]);
                fs.AppendFile("a.txt", "line4");
                fs.DeleteFile("a.txt");

                var staged = journal.List(10);
                var okRecorded = staged.Count == 4
                    && staged.Select(s => s.Action).SequenceEqual(["写入文件", "编辑文件", "追加内容", "删除文件"])
                    && !File.Exists(Path.Combine(undoRoot, "a.txt"));

                // 撤销 1 次：删除 → 内容回来（含追加的 line4，且换行语义正确）
                var undoDelete = journal.Undo(1);
                var afterDeleteUndo = File.ReadAllText(Path.Combine(undoRoot, "a.txt"));
                var okUndoDelete = undoDelete.Undone == 1
                    && afterDeleteUndo == "line1\nline2\nLINE3\nline4";

                // 撤销剩下 3 次：追加 → 编辑 → 写入，回到最初的 line1/line2
                var undoRest = journal.Undo(3);
                var okUndoRest = undoRest.Undone == 3
                    && File.ReadAllText(Path.Combine(undoRoot, "a.txt")) == "line1\nline2\n"
                    && journal.Count == 0;

                // 3) 外部改动保护：撤销前文件被改过 → 跳过；--force 才覆盖
                File.WriteAllText(Path.Combine(undoRoot, "b.txt"), "第一版");
                fs.WriteFile("b.txt", "agent 写入");
                File.WriteAllText(Path.Combine(undoRoot, "b.txt"), "用户手动改过");
                var skip = journal.Undo(1);
                var okGuard = skip.Undone == 0 && skip.Details.Any(d => d.Contains("又被修改过"))
                    && File.ReadAllText(Path.Combine(undoRoot, "b.txt")) == "用户手动改过";
                var forced = journal.Undo(1, force: true);
                var okForce = forced.Undone == 1
                    && File.ReadAllText(Path.Combine(undoRoot, "b.txt")) == "第一版"
                    && journal.Count == 0;

                // 4) 字节级还原：GBK 文件撤销后仍是 GBK（不会被悄悄转成 UTF-8）
                var gbk = System.Text.Encoding.GetEncoding("GBK");
                var gbkPath = Path.Combine(undoRoot, "gbk.txt");
                File.WriteAllBytes(gbkPath, gbk.GetBytes("中文原内容"));
                fs.EditFile("gbk.txt", [new FileSystemPlugin.EditOperation { OldText = "原内容", NewText = "新内容" }]);
                journal.Undo(1);
                var gbkBack = File.ReadAllBytes(gbkPath);
                var okBytes = gbkBack.SequenceEqual(gbk.GetBytes("中文原内容"))
                    && System.Text.Encoding.UTF8.GetString(gbkBack) != "中文原内容"; // 若被转成 UTF-8 字节就不相等

                // 5) 空日志 / 超限提示
                var empty = journal.Undo(1);
                var okEmpty = empty.Undone == 0 && empty.Details.Count == 1 && empty.Details[0].Contains("没有可撤销");

                Console.WriteLine($"  新建→撤销删除: {(okCreate ? "OK" : "FAIL")}");
                Console.WriteLine($"  四类改动依次记录: {(okRecorded ? "OK" : "FAIL")}");
                Console.WriteLine($"  删除/追加/编辑/写入逐层还原: {(okUndoDelete && okUndoRest ? "OK" : "FAIL")}");
                Console.WriteLine($"  外部改动保护/force: {(okGuard && okForce ? "OK" : "FAIL")}");
                Console.WriteLine($"  GBK 字节级还原: {(okBytes ? "OK" : "FAIL")}");
                Console.WriteLine($"  空日志提示: {(okEmpty ? "OK" : "FAIL")}");
                Console.WriteLine($"  【测试 3.22】{(okCreate && okRecorded && okUndoDelete && okUndoRest && okGuard && okForce && okBytes && okEmpty ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(undoRoot, recursive: true); } catch { /* 清理失败不影响测试结论 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.23 模型切换（ModelSelector 纯逻辑）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.23】模型切换（ModelSelector）");

            const string def = "base-model";

            // 空参数 / default 别名 → 配置默认；其它 → 原样（去空白）
            var okEmpty = ModelSelector.Resolve("", def) == def
                       && ModelSelector.Resolve("   ", def) == def
                       && ModelSelector.Resolve(null, def) == def;
            var okDefault = ModelSelector.Resolve("default", def) == def
                         && ModelSelector.Resolve("  DEFAULT  ", def) == def;
            var okNamed = ModelSelector.Resolve("fast-model", def) == "fast-model"
                       && ModelSelector.Resolve("  big-model  ", def) == "big-model";

            // 列表：当前模型标 *、默认模型标 (默认)、预置模型去重且保序
            var text = ModelSelector.FormatList("fast-model", def, ["fast-model", "big-model", "FAST-MODEL", "", "big-model"]);
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            var okCurrent = text.Contains("当前模型: fast-model");
            var okStar = lines.Any(l => l.StartsWith("* ") && l.Contains("fast-model"));
            var okDefaultMark = lines.Any(l => l.StartsWith("  ") && l.Contains("base-model") && l.Contains("(默认)"));
            var okDedup = lines.Count(l => l.EndsWith("fast-model")) == 1
                       && lines.Count(l => l.EndsWith("big-model")) == 1;

            // 首行（当前模型）：默认时不提「切回」，切走后提示切换来源
            var defaultFirstLine = ModelSelector.FormatList(def, def, null).ReplaceLineEndings("\n").Split('\n')[0];
            var switchedFirstLine = ModelSelector.FormatList("fast-model", def, null).ReplaceLineEndings("\n").Split('\n')[0];
            var okIsDefault = defaultFirstLine.Contains("（配置默认）") && !defaultFirstLine.Contains("切回");
            var okSwitched = switchedFirstLine.Contains("配置默认 base-model") && switchedFirstLine.Contains("切回");

            // 真正生效的切换载体：ChatClient 的 CurrentModel 语义
            // （每次请求单独带模型名，切换只改这个状态；这里只验证状态机，不触网）
            var chat = new ChatClient(new HttpClient(), new Uri("http://127.0.0.1:1/v1"), "k", def);
            var okChatDefault = chat.CurrentModel == def && chat.DefaultModel == def;
            chat.CurrentModel = "fast-model";
            var okChatSwitch = chat.CurrentModel == "fast-model";
            chat.CurrentModel = "   ";
            var okChatBlankFallsBack = chat.CurrentModel == def;      // 空/空白 → 回默认
            chat.CurrentModel = "  big-model  ";
            var okChatTrim = chat.CurrentModel == "big-model";

            var ok = okEmpty && okDefault && okNamed && okCurrent && okStar && okDefaultMark && okDedup && okIsDefault && okSwitched
                  && okChatDefault && okChatSwitch && okChatBlankFallsBack && okChatTrim;
            Console.WriteLine($"  【测试 3.23】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.24 Token 用量统计与成本（OpenAiWire.ToUsage / TokenUsageTracker / TokenCost）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.24】Token 用量统计与成本");

            // 提取 OpenAI 线上 usage：prompt/completion + 缓存与推理明细（网关原样的 snake_case JSON）
            static TokenUsage? ParseUsage(string json) => OpenAiWire.ToUsage(
                JsonSerializer.Deserialize(json, LlmJsonContext.Default.ChatCompletionChunk)?.Usage);
            var u1 = ParseUsage("""{"choices":[],"usage":{"prompt_tokens":1200,"completion_tokens":340,"total_tokens":1540,"prompt_tokens_details":{"cached_tokens":500},"completion_tokens_details":{"reasoning_tokens":40}}}""");
            var okExtract = u1 is { } v1
                && v1.PromptTokens == 1200 && v1.CompletionTokens == 340
                && v1.CachedTokens == 500 && v1.ReasoningTokens == 40
                && v1.Requests == 1 && v1.TotalTokens == 1540;

            // 没有明细时缓存/推理记 0；无 usage / usage 为 null / 字段都不认识的对象都返回 null
            var u2 = ParseUsage("""{"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":2}}""");
            var okAltNames = u2 is { } v2 && v2.PromptTokens == 10 && v2.CompletionTokens == 2 && v2.CachedTokens == 0;
            var okNoUsage = ParseUsage("""{"choices":[],"usage":null}""") is null
                         && ParseUsage("""{"choices":[]}""") is null
                         && ParseUsage("""{"choices":[],"usage":{"foo":1}}""") is null;

            // 累计：总计 + 按模型分组（模型名大小写不敏感，拼写不同也归并到同一项）
            var tracker = new TokenUsageTracker();
            tracker.Record("Model-A", new TokenUsage(100, 20, 0, 0, 1));
            tracker.Record("model-a", new TokenUsage(50, 5, 10, 0, 1));
            tracker.Record("Model-B", new TokenUsage(7, 3, 0, 0, 1));
            var total = tracker.Total;
            var okTracker = total.PromptTokens == 157 && total.CompletionTokens == 28 && total.Requests == 3
                         && tracker.ByModel.Count == 2
                         && tracker.ByModel["MODEL-A"].PromptTokens == 150
                         && tracker.LastRequest.PromptTokens == 7
                         && tracker.LastModel == "Model-B";

            // 差分（本轮 = 结束后 - 开始前），减到负数时按 0 处理
            var diff = new TokenUsage(10, 5, 0, 0, 3) - new TokenUsage(3, 2, 0, 0, 1);
            var okDiff = diff.PromptTokens == 7 && diff.CompletionTokens == 3 && diff.Requests == 2
                      && (new TokenUsage(1, 1, 0, 0, 0) - new TokenUsage(9, 9, 0, 0, 2)).PromptTokens == 0;

            // 成本：输入 1M×$3 + 输出 0.5M×$15 = $10.5
            var price = new ModelPricing { InputPerMillion = 3m, OutputPerMillion = 15m };
            var okCost = TokenCost.Compute(new TokenUsage(1_000_000, 500_000, 0, 0, 1), price) == 10.5m
                      // 缓存命中的输入按缓存价 $1：0.5M×$1 + 0.5M×$3 + 0.5M×$15 = $9.5
                      && TokenCost.Compute(new TokenUsage(1_000_000, 500_000, 500_000, 0, 1),
                             new ModelPricing { InputPerMillion = 3m, OutputPerMillion = 15m, CachedInputPerMillion = 1m }) == 9.5m
                      // 未配置缓存价 → 缓存部分按普通输入价
                      && TokenCost.Compute(new TokenUsage(1_000_000, 0, 500_000, 0, 1), price) == 3m
                      // 没有价格 → null（不显示成本）
                      && TokenCost.Compute(new TokenUsage(100, 10, 0, 0, 1), null) is null;

            // 展示格式（千分位 + 缓存/推理明细）
            var usageLine = TokenUsageFormatter.Format(new TokenUsage(1234, 56, 78, 9, 2));
            var okFormat = usageLine.Contains("输入 1,234") && usageLine.Contains("输出 56")
                        && usageLine.Contains("合计 1,290 tokens")
                        && usageLine.Contains("缓存命中 78") && usageLine.Contains("推理 9");
            var okCostFormat = TokenCost.Format(0.001234m) == "$0.001234" && TokenCost.Format(1.5m) == "$1.5";

            var ok = okExtract && okAltNames && okNoUsage && okTracker && okDiff && okCost && okFormat && okCostFormat;
            Console.WriteLine($"  【测试 3.24】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.25 Markdown 渲染与代码高亮
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.25】Markdown 渲染与代码高亮");

            // 关闭渲染（管道/CI）→ 原样透传，绝不混入 ANSI
            var raw = "# 标题\n**粗体**\n";
            var okRaw = MarkdownRenderer.Render(raw, ansi: false) == raw && MarkdownRenderer.Render(null, true) == "";

            var md = "# 一级标题\n\n这是 **粗体** 与 `code` 以及 *斜体*。\n\n- 项目一\n1. 项目二\n\n> 引用\n\n---\n\n"
                   + "```csharp\nvar x = 42; // 注释\n```\n\n见 [文档](https://x.dev)";
            var rendered = MarkdownRenderer.Render(md, ansi: true);
            var okHeading = rendered.Contains("一级标题") && !rendered.Contains("# 一级标题")
                         && rendered.Contains("\x1b[1m");
            var okBold = rendered.Contains("\x1b[1m粗体");
            var okInlineCode = rendered.Contains("\x1b[93mcode");
            var okItalic = rendered.Contains("\x1b[3m斜体");
            // 列表符号/引用竖线与正文之间有 ANSI 着色边界，按片段断言
            var okList = rendered.Contains("- ") && rendered.Contains("项目一")
                      && rendered.Contains("1. ") && rendered.Contains("项目二");
            var okQuote = rendered.Contains("│ ") && rendered.Contains("引用");
            var okHr = rendered.Contains("──────");
            var okFence = rendered.Contains("csharp") && rendered.Contains("  │")
                       && rendered.Contains("\x1b[94mvar")            // 关键字
                       && rendered.Contains("\x1b[90m// 注释")         // 注释
                       && rendered.Contains("\x1b[93m42");            // 数字（字符串里的 42 也会命中，这里只验证存在）
            var okLink = rendered.Contains("\x1b[4m文档") && rendered.Contains("https://x.dev");

            // 流式分片：半行留在缓冲里，跨 chunk 拼起来与整段渲染一致
            var stream = new MarkdownStreamRenderer(ansi: true);
            var partA = stream.Write("# 标");
            var partB = stream.Write("题\n中文");
            var tail = stream.Flush();
            var okSplit = partA.Length == 0 && partB.Contains("标题") && !partB.Contains("中文") && tail == "中文";

            // 未闭合的代码围栏在 Flush 时自动闭合
            var openFence = new MarkdownStreamRenderer(ansi: true);
            var fenceHead = openFence.Write("```js\nlet x = 1\n");
            var fenceTail = openFence.Flush();
            var okUnclosed = fenceHead.Contains("js") && fenceHead.Contains("  │") && fenceTail.Contains("└");

            // 无语言标识的代码块用「代码」标注；未知语言不崩
            var unknown = MarkdownRenderer.Render("```\nplain text\n```", ansi: true);
            var okUnknown = unknown.Contains("代码") && unknown.Contains("plain text");

            // 表格：GFM 管道表 → 带边框的对齐表格（CJK 按 2 列，右对齐由分隔行 ---: 决定）
            var tableMd = "| 名称 | 数量 |\n| --- | ---: |\n| 苹果 | 3 |\n| 香蕉 | 12 |";
            var tableOut = MarkdownRenderer.Render(tableMd, ansi: true);
            var tablePlain = CommandPlugin.StripAnsi(tableOut);
            var tableLines = tablePlain.Split('\n');
            var okTable = tablePlain.Contains("┌──────┬──────┐")
                && tablePlain.Contains("│ 名称 │ 数量 │")
                && tablePlain.Contains("│ 苹果 │    3 │")      // 右对齐：3 前面补 3 个空格
                && tablePlain.Contains("│ 香蕉 │   12 │")
                && tablePlain.Contains("└──────┴──────┘")
                && !tablePlain.Contains("| --- |")
                && tableOut.Contains("\x1b[1m名称")               // 表头加粗
                && tableLines.Length == 6
                && tableLines.All(l => TerminalUi.DisplayWidth(l) == TerminalUi.DisplayWidth(tableLines[0]));

            // 单元格内的转义竖线不切列
            var escapedTable = CommandPlugin.StripAnsi(MarkdownRenderer.Render(
                "| 表达式 | 说明 |\n| --- | --- |\n| a \\| b | 竖线 |", ansi: true));
            var okTableEscape = escapedTable.Contains("a | b") && escapedTable.Contains("竖线");

            // 流式：表格行跨 chunk 缓冲，遇到非表格行时整表输出且后续正文顺序正确
            var tableStream = new MarkdownStreamRenderer(ansi: true);
            var ts1 = tableStream.Write("| A | B |\n| -");
            var ts2 = tableStream.Write("-- | --- |\n| 1 | 2 |\n结束\n");
            var ts3 = tableStream.Flush();
            var okTableStream = ts1.Length == 0 && ts2.Contains("┌") && ts2.Contains("结束")
                && CommandPlugin.StripAnsi(ts1 + ts2 + ts3).Contains("│ 1 │ 2 │") && ts3.Length == 0;

            // 普通文本里出现竖线不会被当成表格
            var pipeProse = MarkdownRenderer.Render("a | b 只是文本\n下一行", ansi: true);
            var okPipeProse = !pipeProse.Contains("┌") && pipeProse.Contains("a | b 只是文本") && pipeProse.Contains("下一行");

            // 宽度上限：整表不超过 maxWidth，超长单元格截断为 ASCII "..."
            var wideTable = "| 列一 | 列二 | 列三 |\n| --- | --- | --- |\n| 很长的内容很长的内容 | 另一段很长的内容 | 第三段很长 |";
            var cappedTable = CommandPlugin.StripAnsi(MarkdownRenderer.Render(wideTable, ansi: true, maxWidth: 30));
            var cappedLines = cappedTable.Split('\n');
            var okTableWidth = cappedLines.All(l => TerminalUi.DisplayWidth(l) <= 30) && cappedTable.Contains("...");

            var ok = okRaw && okHeading && okBold && okInlineCode && okItalic && okList && okQuote && okHr
                  && okFence && okLink && okSplit && okUnclosed && okUnknown
                  && okTable && okTableEscape && okTableStream && okPipeProse && okTableWidth;
            if (!ok)
                Console.WriteLine($"  [dbg325] raw={okRaw} head={okHeading} bold={okBold} code={okInlineCode} "
                    + $"italic={okItalic} list={okList} quote={okQuote} hr={okHr} fence={okFence} link={okLink} "
                    + $"split={okSplit} unclosed={okUnclosed} unknown={okUnknown} table={okTable} "
                    + $"escape={okTableEscape} tstream={okTableStream} prose={okPipeProse} width={okTableWidth}");
            Console.WriteLine($"  【测试 3.25】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.26 会话搜索（SessionSearch / SessionStore.Search）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.26】会话搜索（/search）");

            var jsonLines = new[]
            {
                "{\"role\":\"user\",\"ts\":\"2026-10-24T10:00:00\",\"content\":\"请生成合同模板\"}",
                "{\"role\":\"assistant\",\"ts\":\"2026-10-24T10:00:05\",\"content\":\"已写入 合同.html\"}",
                "{\"role\":\"tool_call\",\"ts\":\"2026-10-24T10:00:06\",\"plugin\":\"FileSystemPlugin\",\"function\":\"write_file\",\"arguments\":{\"path\":\"a.html\"}}",
                "{\"role\":\"tool_result\",\"ts\":\"2026-10-24T10:00:07\",\"plugin\":\"FileSystemPlugin\",\"function\":\"write_file\",\"result\":\"已写入 a.html\",\"isError\":false}",
                "{\"role\":\"meta\",\"ts\":\"2026-10-24T10:00:08\",\"summary\":\"早期摘要：合同模板任务\"}",
                "{\"role\":\"user\",\"ts\":\"2026-10-24T10:00:09\",\"content\":\"Hello World\"}",
                "这不是 JSON",
                "",
            };

            var hits = SessionSearch.SearchLines("20261024-100000", jsonLines, "合同");
            var okRoles = hits.Count == 3
                       && hits.Any(h => h.Role == "user") && hits.Any(h => h.Role == "assistant")
                       && hits.Any(h => h.Role == "meta")
                       && hits.All(h => h.SessionId == "20261024-100000")
                       && hits.All(h => h.Text.Contains("合同"));

            // 大小写不敏感 + 工具调用按 plugin.function 命中 + 坏行跳过
            var fnHits = SessionSearch.SearchLines("s", jsonLines, "WRITE_FILE");
            var okToolCall = fnHits.Count == 1 && fnHits[0].Role == "tool_call"
                          && fnHits[0].Text == "FileSystemPlugin.write_file";
            var okCase = SessionSearch.SearchLines("s", jsonLines, "hello").Count == 1;

            // 上限截断 + 空关键词
            var okLimit = SessionSearch.SearchLines("s", jsonLines, "合同", maxResults: 1).Count == 1
                       && SessionSearch.SearchLines("s", jsonLines, "  ").Count == 0;

            // 过长文本生成带省略号、单行化的片段
            var longText = new string('x', 100) + "关键词" + new string('y', 100) + "\n尾巴";
            var snippet = SessionSearch.MakeSnippet(longText, 100, 3);
            var okSnippet = snippet.StartsWith('…') && snippet.EndsWith('…') && snippet.Contains("关键词")
                         && !snippet.Contains('\n') && snippet.Length < longText.Length;

            // 文件级搜索：按会话文件聚合（临时目录，不触碰真实会话）
            var tmp = Path.Combine(Path.GetTempPath(), "skagent-search-" + Guid.NewGuid().ToString("N"));
            bool okStore;
            try
            {
                Directory.CreateDirectory(tmp);
                File.WriteAllText(Path.Combine(tmp, "20261024-100000.jsonl"),
                    string.Join(Environment.NewLine, jsonLines), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(tmp, "20261024-110000.jsonl"),
                    "{\"role\":\"user\",\"ts\":\"2026-10-24T11:00:00\",\"content\":\"另一段对话\"}",
                    new UTF8Encoding(false));

                var store = new SessionStore(tmp);
                var storeHits = store.Search("合同", 50);
                okStore = storeHits.Count == 3
                       && storeHits.All(h => h.SessionId == "20261024-100000")
                       && store.Search("不存在的内容", 50).Count == 0;
            }
            finally
            {
                try { Directory.Delete(tmp, recursive: true); } catch { }
            }

            var ok = okRoles && okToolCall && okCase && okLimit && okSnippet && okStore;
            if (!ok)
                Console.WriteLine($"  [dbg326] roles={okRoles} tool={okToolCall} case={okCase} limit={okLimit} "
                    + $"snippet={okSnippet} store={okStore}");
            Console.WriteLine($"  【测试 3.26】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.27 MCP resources / prompts 插件（离线：无连接时的友好降级）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.27】MCP resources / prompts 插件");

            var mcp = new McpResourcesPlugin();
            var r1 = await mcp.ListResourcesAsync("");
            var r2 = await mcp.ReadResourceAsync("nope", "file:///a.md");
            var r3 = await mcp.ListPromptsAsync("");
            var r4 = await mcp.GetPromptAsync("nope", "some-prompt");
            var r5 = await mcp.ReadResourceAsync("", "");
            var r6 = await mcp.GetPromptAsync("", "");

            var ok = r1.Contains("没有已连接的 MCP 服务器")
                  && r2.Contains("未找到已连接的 MCP 服务器")
                  && r3.Contains("没有已连接的 MCP 服务器")
                  && r4.Contains("未找到已连接的 MCP 服务器")
                  && r5.Contains("未找到已连接的 MCP 服务器")
                  && r6.Contains("未找到已连接的 MCP 服务器")
                  && McpPlugin.ConnectedServers.Count == 0;
            if (!ok)
                Console.WriteLine($"  [dbg327] r1={r1} | r2={r2} | r3={r3} | r4={r4} | r5={r5} | r6={r6}");
            Console.WriteLine($"  【测试 3.27】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.28 文件审批模式（ask / auto / deny，/approve）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.28】文件审批模式（/approve）");

            var parseOk = FileApprovalPolicy.TryParse("ask", out var mAsk) && mAsk == FileApprovalMode.Ask
                && FileApprovalPolicy.TryParse("AUTO", out var mAuto) && mAuto == FileApprovalMode.Auto
                && FileApprovalPolicy.TryParse("拒绝", out var mDeny) && mDeny == FileApprovalMode.Deny
                && FileApprovalPolicy.TryParse("自动确认", out var mZh) && mZh == FileApprovalMode.Auto
                && !FileApprovalPolicy.TryParse("whatever", out _);
            var descOk = FileApprovalPolicy.Describe(FileApprovalMode.Deny).Contains("deny");

            // ApproveFileChanges=false：ask 降级为 auto，但显式 deny 不能被降级
            var offAsk = new FileApprovalPolicy(askByDefault: false, FileApprovalMode.Ask);
            var offDeny = new FileApprovalPolicy(askByDefault: false, FileApprovalMode.Deny);
            var modeOk = offAsk.EffectiveMode == FileApprovalMode.Auto
                      && offDeny.EffectiveMode == FileApprovalMode.Deny;

            var gateRoot = Path.Combine(Path.GetTempPath(), "skagent-approve-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(gateRoot);
            var policy = new FileApprovalPolicy(true, FileApprovalMode.Deny);
            var fsGate = new FileSystemPlugin(gateRoot, approveChanges: true, approval: policy);
            var gateFile = Path.Combine(gateRoot, "gate.txt");

            // deny：连新建文件也拒绝
            var denyWrite = fsGate.WriteFile("gate.txt", "内容");
            var denyNew = !File.Exists(gateFile) && denyWrite.Contains("deny");

            // auto：写成功
            policy.Mode = FileApprovalMode.Auto;
            var autoWrite = fsGate.WriteFile("gate.txt", "内容");
            var autoOk = File.Exists(gateFile) && autoWrite.Contains("已写入");

            // deny：编辑/追加/删除都拒绝，原文件保持不变
            policy.Mode = FileApprovalMode.Deny;
            var denyEdit = fsGate.EditFile("gate.txt", [new FileSystemPlugin.EditOperation { OldText = "内容", NewText = "改后" }]);
            var denyAppend = fsGate.AppendFile("gate.txt", "追加");
            var denyDelete = fsGate.DeleteFile("gate.txt");
            var unchanged = File.Exists(gateFile) && File.ReadAllText(gateFile) == "内容"
                         && denyEdit.Contains("deny") && denyAppend.Contains("deny") && denyDelete.Contains("deny");

            // auto：删除放行
            policy.Mode = FileApprovalMode.Auto;
            var autoDelete = fsGate.DeleteFile("gate.txt");
            var deleteOk = !File.Exists(gateFile) && autoDelete.Contains("已删除");

            try { Directory.Delete(gateRoot, true); } catch { }

            var ok = parseOk && descOk && modeOk && denyNew && autoOk && unchanged && deleteOk;
            if (!ok)
                Console.WriteLine($"  [dbg328] parse={parseOk} desc={descOk} mode={modeOk} denyNew={denyNew} auto={autoOk} unchanged={unchanged} del={deleteOk}"
                    + $" | w={denyWrite} | e={denyEdit} | a={denyAppend} | d={denyDelete}");
            Console.WriteLine($"  【测试 3.28】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.29 可配置上限（MaxToolSteps / MaxHistoryMessages / MaxCommandOutputChars / MaxSubagentSteps）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.29】可配置上限");

            var s = new AgentSettings();
            var defaultsOk = s.MaxToolSteps == 150 && s.MaxHistoryMessages == 60
                          && s.MaxCommandOutputChars == 51200 && s.MaxSubagentSteps == 10
                          && s.MaxContextTokens == 120000;

            // 命令输出上限可配：小上限触发截断，大上限原样返回，低于 4KB 会被夹住
            var spillDir = Path.Combine(Path.GetTempPath(), "skagent-limit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(spillDir);
            var big = new string('x', 20_000);
            var tinyCap = CommandPlugin.LimitOutput("echo", big, spillDir, maxOutputChars: 4 * 1024);
            var bigCap = CommandPlugin.LimitOutput("echo", big, spillDir, maxOutputChars: 64 * 1024);
            var clamped = CommandPlugin.LimitOutput("echo", new string('y', 8000), spillDir, maxOutputChars: 1);
            var capOk = tinyCap.Contains("输出已截断") && bigCap == big
                     && clamped.Contains("仅显示前 4096") && clamped.Contains("输出已截断");
            try { Directory.Delete(spillDir, true); } catch { }

            // 子代理默认步数：0 → 用配置默认；越界被夹取
            var subDefault = new SubagentPlugin(new ToolRegistry(), OfflineChat, () => null, defaultMaxSteps: 0);
            var subExplicit = new SubagentPlugin(new ToolRegistry(), OfflineChat, () => null, defaultMaxSteps: 25);
            var subOver = new SubagentPlugin(new ToolRegistry(), OfflineChat, () => null, defaultMaxSteps: 999);
            var subOk = subDefault.DefaultMaxSteps == 10 && subExplicit.DefaultMaxSteps == 25
                     && subOver.DefaultMaxSteps == 50;

            var ok = defaultsOk && capOk && subOk;
            if (!ok)
                Console.WriteLine($"  [dbg329] defaults={defaultsOk} cap={capOk} sub={subOk}"
                    + $" | tiny={tinyCap.Length} big={bigCap.Length} clamp={clamped.Length}"
                    + $" | sub={subDefault.DefaultMaxSteps}/{subExplicit.DefaultMaxSteps}/{subOver.DefaultMaxSteps}");
            Console.WriteLine($"  【测试 3.29】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.30 工具契约特性（[ToolContract] → 系统提示 / 安静调用判定）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.30】工具契约特性（ToolContract）");

            // ① 每个标注了 [Tool] 的方法都必须有 [ToolContract]，否则新增工具会漏掉契约。
            //    E2ETest 直接编入 SKAgent 源文件，用例里的探针工具（全局命名空间）也在同一程序集，只看 SKAgent.* 的类型。
            var missing = new List<string>();
            foreach (var type in typeof(ToolContracts).Assembly.GetTypes())
            {
                if (type.IsAbstract && !type.IsSealed) continue;
                if (type.Namespace?.StartsWith("SKAgent", StringComparison.Ordinal) != true) continue;
                foreach (var method in type.GetMethods(
                             BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
                {
                    var fn = method.GetCustomAttribute<ToolAttribute>(inherit: false);
                    if (fn is null) continue;
                    var name = fn.Name ?? method.Name;
                    if (!ToolContracts.TryGet(name, out _)) missing.Add(name);
                }
            }
            var okCoverage = missing.Count == 0 && ToolContracts.Count >= 51;
            Console.WriteLine($"  覆盖全部 ToolFunction: {ToolContracts.Count} 条，缺失 {missing.Count} 条 → {(okCoverage ? "OK" : "FAIL")}"
                + (missing.Count > 0 ? $"（{string.Join("、", missing)}）" : ""));

            // ② 安静判定：会打印 diff / 确认框 / 清单边界的工具必须非安静
            var quietTrue = ToolContracts.IsQuiet("read_file") && ToolContracts.IsQuiet("run_command")
                         && ToolContracts.IsQuiet("invoke_subagent") && ToolContracts.IsQuiet("todo_write")
                         && ToolContracts.IsQuiet("git_diff") && ToolContracts.IsQuiet("mcp_list_resources");
            var quietFalse = !ToolContracts.IsQuiet("write_file") && !ToolContracts.IsQuiet("append_file")
                          && !ToolContracts.IsQuiet("delete_file") && !ToolContracts.IsQuiet("edit_file")
                          && !ToolContracts.IsQuiet("show_intent") && !ToolContracts.IsQuiet("clarify")
                          && !ToolContracts.IsQuiet("create_skill")
                          && !ToolContracts.IsQuiet("not_a_tool") && !ToolContracts.IsQuiet(null);
            var okQuiet = quietTrue && quietFalse;
            Console.WriteLine($"  安静判定（默认不安静）: {okQuiet} → {(okQuiet ? "OK" : "FAIL")}");

            // ③ 契约内容：Snippet 非空、Plugin.fn 末段可回退命中
            var okSnippet = ToolContracts.TryGet("edit_file", out var editContract)
                         && editContract.Snippet.Length > 0 && editContract.Guidelines.Count >= 1
                         && ToolContracts.TryGet("SomePlugin.read_file", out var readContract)
                         && readContract.Quiet
                         && !ToolContracts.TryGet("", out _);
            Console.WriteLine($"  契约内容 / Plugin.fn 回退: {okSnippet} → {(okSnippet ? "OK" : "FAIL")}");

            // ④ 系统提示只渲染当前实际注册的工具
            var section = ToolPromptCatalog.BuildSection(["read_file", "edit_file"]);
            var okSection = section.Contains("- read_file（") && section.Contains("- edit_file（")
                         && !section.Contains("invoke_subagent") && !section.Contains("note_knowledge")
                         && section.Split('\n').All(l => l.StartsWith("- read_file（") || l.StartsWith("- edit_file（"));
            Console.WriteLine($"  按实际注册工具渲染: {okSection} → {(okSection ? "OK" : "FAIL")}");

            // ⑤ 转义引导：多行/含引号脚本必须写成文件再执行（防止模型反复在 -c 内联上踩引号坑）
            var okEscaping = ToolContracts.TryGet("run_command", out var cmdContract)
                          && cmdContract.Guidelines.Any(g => g.Contains("write_file") && g.Contains("脚本文件"))
                          && ToolPromptCatalog.BuildSection(["run_command"]).Contains("脚本文件");
            Console.WriteLine($"  run_command 转义引导: {okEscaping} → {(okEscaping ? "OK" : "FAIL")}");

            var ok = okCoverage && okQuiet && okSnippet && okSection && okEscaping;
            Console.WriteLine($"  【测试 3.30】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.31 并行工具调用（Parallel 标记 + 相邻分组）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.31】并行工具调用");

            // ① 纯读工具可并行；写操作 / 弹确认框 / 打印清单的一律不可并行
            var parallelTrue = ToolContracts.IsParallel("read_file") && ToolContracts.IsParallel("grep")
                            && ToolContracts.IsParallel("glob") && ToolContracts.IsParallel("git_diff")
                            && ToolContracts.IsParallel("read_json_path") && ToolContracts.IsParallel("todo_read")
                            && ToolContracts.IsParallel("mcp_read_resource") && ToolContracts.IsParallel("http_get");
            var parallelFalse = !ToolContracts.IsParallel("write_file") && !ToolContracts.IsParallel("edit_file")
                             && !ToolContracts.IsParallel("append_file") && !ToolContracts.IsParallel("delete_file")
                             && !ToolContracts.IsParallel("run_command") && !ToolContracts.IsParallel("http_post")
                             && !ToolContracts.IsParallel("todo_write") && !ToolContracts.IsParallel("clarify")
                             && !ToolContracts.IsParallel("invoke_subagent") && !ToolContracts.IsParallel("show_intent")
                             && !ToolContracts.IsParallel("not_a_tool") && !ToolContracts.IsParallel(null);
            var okFlags = parallelTrue && parallelFalse;
            Console.WriteLine($"  Parallel 标记（写操作/确认框不可并行）: {okFlags} → {(okFlags ? "OK" : "FAIL")}");

            // ② 相邻可并行工具合并成一组，写操作永远单独一组，顺序不变
            var groups = AgentService.PartitionToolCalls(
                ["read_file", "grep", "write_file", "read_file", "read_json_path", "run_command", "git_diff"]);
            var okGroups = groups.Count == 5
                && groups[0].SequenceEqual([0, 1])
                && groups[1].SequenceEqual([2])
                && groups[2].SequenceEqual([3, 4])
                && groups[3].SequenceEqual([5])
                && groups[4].SequenceEqual([6])
                && AgentService.PartitionToolCalls(["git_status"]).Single().SequenceEqual([0])
                && AgentService.PartitionToolCalls([]).Count == 0;
            Console.WriteLine($"  相邻分组: {string.Join(" | ", groups.Select(g => "[" + string.Join(",", g) + "]"))} → {(okGroups ? "OK" : "FAIL")}");

            // ③ 单个可并行工具不值得开批次（仍走串行路径）
            var single = AgentService.PartitionToolCalls(["read_file"]);
            var okSingle = single.Count == 1 && single[0].Count == 1;
            Console.WriteLine($"  单个工具单独成组: {okSingle} → {(okSingle ? "OK" : "FAIL")}");

            // ④ 并行批次的开始块收成一组缩进树：标题走 `* `，每个调用一行 `  - `，
            //    长路径折行时续行缩进到正文列。旧版逐条 `> 读取文件 …` 与后面的完成行隔开，
            //    5 条 `+ 读取文件` 长得一样，谁对应哪个文件看不出来。
            var parallelItems = new (string Action, string Detail)[]
            {
                ("读取文件", "\"UI/src/views/Sale/CustomerAcquisition/Index.vue\""),
                ("读取文件", "\"Admin/HuaMing.Core/Entities/Sale/Sale_FollowUp.cs\""),
                ("搜索", "\"LastFollowUpTime\"（目录 src）"),
            };
            var startBlock = AgentService.FormatParallelStart(parallelItems, 0);
            var okStart = startBlock.Count == 4
                && startBlock[0] == "* 并行执行 3 个工具"
                && startBlock[1] == "  - 读取文件 \"UI/src/views/Sale/CustomerAcquisition/Index.vue\""
                && startBlock[2] == "  - 读取文件 \"Admin/HuaMing.Core/Entities/Sale/Sale_FollowUp.cs\""
                && startBlock[3] == "  - 搜索 \"LastFollowUpTime\"（目录 src）"
                && !startBlock.Any(l => l.StartsWith("> ", StringComparison.Ordinal));

            // 窄窗口下长路径折行：续行缩进 4 列（与 `  - ` 后的正文列对齐），每行不超宽
            var startNarrow = AgentService.FormatParallelStart(parallelItems, 40);
            var okStartWrap = startNarrow.Count > 4
                && startNarrow.All(l => TerminalUi.DisplayWidth(l) <= 40)
                && startNarrow.Skip(1).All(l => l.StartsWith("  ", StringComparison.Ordinal));

            // ⑤ 总结行：成功 `V … · 耗时`（耗时总是显示，整批只有一个数字有意义）；
            //    有失败时改 `! ` 并附成功/失败计数
            var doneOk = AgentService.FormatParallelDone(5, TimeSpan.FromMilliseconds(400), 0);
            var donePartial = AgentService.FormatParallelDone(5, TimeSpan.FromMilliseconds(400), 1);
            var okDone = doneOk.StartsWith("V 并行执行 5 个工具 · ", StringComparison.Ordinal)
                && !doneOk.Contains("失败", StringComparison.Ordinal)
                && donePartial.StartsWith("! 并行执行 5 个工具 · ", StringComparison.Ordinal)
                && donePartial.Contains("（4 成功 1 失败）", StringComparison.Ordinal);

            // ⑥ 失败明细行点名到具体文件（总结行只说「几个失败」，不点名不知道去看哪个）
            var failureLine = AgentService.FormatParallelFailure(
                "读取文件", "\"Admin/HuaMing.Core/Entities/Sale/Sale_FollowUp.cs\"", "文件不存在: a.cs");
            var okFailure = failureLine.StartsWith("X 读取文件 \"Admin/HuaMing", StringComparison.Ordinal)
                && failureLine.Contains(" — ", StringComparison.Ordinal)
                && failureLine.Contains("文件不存在", StringComparison.Ordinal)
                && !failureLine.Contains("调用失败: ", StringComparison.Ordinal);   // 重复前缀已剥掉
            // 没有 detail 时只显示动作词，不留多余空格
            var okFailureNoDetail = AgentService.FormatParallelFailure("run_command", null, "超时") == "X run_command — 超时";

            Console.WriteLine($"  开始块收成缩进树: {(okStart && okStartWrap ? "OK" : "FAIL")}");
            Console.WriteLine($"  总结行（整批耗时 + 失败计数）: {(okDone ? "OK" : "FAIL")}");
            Console.WriteLine($"  失败明细点名到文件: {(okFailure && okFailureNoDetail ? "OK" : "FAIL")}");

            var ok = okFlags && okGroups && okSingle && okStart && okStartWrap && okDone && okFailure && okFailureNoDetail;
            Console.WriteLine($"  【测试 3.31】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.32 并行子代理（invoke_subagents）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.32】并行子代理");

            // ① 任务清单解析：字符串数组 / 对象数组 / 坏 JSON / 非数组
            var parsed = SubagentPlugin.ParseTasks("[\"任务A\",\"任务B\"]");
            var parsedObj = SubagentPlugin.ParseTasks("[{\"task\":\"任务C\"}]");
            var parsedMixed = SubagentPlugin.ParseTasks("[\" 任务A \", \"\", 123, {\"name\":\"x\"}, {\"task\":\"任务D\"}]");
            var okParse = parsed.SequenceEqual(["任务A", "任务B"])
                       && parsedObj.SequenceEqual(["任务C"])
                       && parsedMixed.SequenceEqual(["任务A", "任务D"])
                       && SubagentPlugin.ParseTasks("not json").Count == 0
                       && SubagentPlugin.ParseTasks("{\"task\":\"x\"}").Count == 0
                       && SubagentPlugin.ParseTasks("").Count == 0
                       && SubagentPlugin.ParseTasks(null).Count == 0;
            Console.WriteLine($"  任务清单解析: {okParse} → {(okParse ? "OK" : "FAIL")}");

            // ② 并行上限：默认 4，越界夹取 1~16
            var subDefault = new SubagentPlugin(new ToolRegistry(), OfflineChat, () => null);
            var subOne = new SubagentPlugin(new ToolRegistry(), OfflineChat, () => null, maxParallelSubagents: 1);
            var subOver = new SubagentPlugin(new ToolRegistry(), OfflineChat, () => null, maxParallelSubagents: 99);
            var subZero = new SubagentPlugin(new ToolRegistry(), OfflineChat, () => null, maxParallelSubagents: 0);
            var okLimit = subDefault.MaxParallelSubagents == 4 && subOne.MaxParallelSubagents == 1
                       && subOver.MaxParallelSubagents == 16 && subZero.MaxParallelSubagents == 4;
            Console.WriteLine($"  并行上限夹取: {subDefault.MaxParallelSubagents}/{subOne.MaxParallelSubagents}/{subOver.MaxParallelSubagents}/{subZero.MaxParallelSubagents} → {(okLimit ? "OK" : "FAIL")}");

            // ③ 配置默认值接通
            var cfg = new AgentSettings();
            var okCfg = cfg.MaxParallelSubagents == 4;
            Console.WriteLine($"  配置默认 MaxParallelSubagents: {cfg.MaxParallelSubagents} → {(okCfg ? "OK" : "FAIL")}");

            var ok = okParse && okLimit && okCfg;
            Console.WriteLine($"  【测试 3.32】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.33 计划模式（/plan：只读调研 + 产出方案）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.33】计划模式（/plan）");

            // ① 开关语义：计划模式拦截写类工具，读类工具照常可用，关闭后恢复
            var planPolicy = new ToolPolicy();
            var okBefore = planPolicy.IsAllowed("write_file", out _) && planPolicy.IsAllowed("read_file", out _);
            planPolicy.PlanMode = true;
            var blockedWrite = planPolicy.IsAllowed("write_file", out var planDenial);
            var blockedEdit = planPolicy.IsAllowed("Plugin.edit_file", out _);
            var blockedCmd = planPolicy.IsAllowed("run_command", out _);
            var blockedNote = planPolicy.IsAllowed("note_knowledge", out _);
            var allowedRead = planPolicy.IsAllowed("read_file", out _) && planPolicy.IsAllowed("Plugin.grep", out _)
                           && planPolicy.IsAllowed("git_status", out _);
            planPolicy.PlanMode = false;
            var restored = planPolicy.IsAllowed("write_file", out _);
            var okSwitch = okBefore && !blockedWrite && !blockedEdit && !blockedCmd && !blockedNote
                        && allowedRead && restored
                        && planDenial.Contains("计划模式") && planDenial.Contains("write_file");
            Console.WriteLine($"  开关语义（拦截写/放行读/关闭恢复）: {okSwitch} → {(okSwitch ? "OK" : "FAIL")}");

            // ② 策略摘要与配置无关（计划模式是会话开关，不来自 appsettings）
            planPolicy.PlanMode = true;
            var okDescribe = planPolicy.Describe().Contains("计划模式") && !new ToolPolicy().IsRestricted;
            Console.WriteLine($"  策略摘要含计划模式、默认不启用: {okDescribe} → {(okDescribe ? "OK" : "FAIL")}");

            // ③ 参数解析：空 = 切换，on/off = 显式设置，status/非法值 = 只查看
            var okParse = AgentService.ParsePlanModeArgument("", false) == true
                       && AgentService.ParsePlanModeArgument("", true) == false
                       && AgentService.ParsePlanModeArgument(null, false) == true
                       && AgentService.ParsePlanModeArgument("on", false) == true
                       && AgentService.ParsePlanModeArgument(" OFF ", true) == false
                       && AgentService.ParsePlanModeArgument("enable", false) == true
                       && AgentService.ParsePlanModeArgument("false", true) == false
                       && AgentService.ParsePlanModeArgument("status", true) is null
                       && AgentService.ParsePlanModeArgument("whatever", false) is null;
            Console.WriteLine($"  参数解析（切换/on/off/status）: {okParse} → {(okParse ? "OK" : "FAIL")}");

            // ④ 命令候选里有 /plan（否则「有命令但按不出来」）
            var okSuggestion = InputBuffer.MatchCommands("/plan").Any(c => c.Command == "/plan")
                            && InputBuffer.CommandDefinitions.Any(c => c.Command == "/plan");
            Console.WriteLine($"  命令候选含 /plan: {okSuggestion} → {(okSuggestion ? "OK" : "FAIL")}");

            var ok = okSwitch && okDescribe && okParse && okSuggestion;
            Console.WriteLine($"  【测试 3.33】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.34 @文件引用（FileMention）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.34】@文件引用（FileMention）");

            var mentionDir = Path.Combine(Path.GetTempPath(), "skagent-mention-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(mentionDir, "sub"));
            try
            {
                File.WriteAllText(Path.Combine(mentionDir, "a.txt"), "hello 世界", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(mentionDir, "sub", "b.cs"), "class B { }", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(mentionDir, "my file.txt"), "spaced", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(mentionDir, "big.txt"), new string('x', 500), new UTF8Encoding(false));
                File.WriteAllBytes(Path.Combine(mentionDir, "fake.png"), [0x89, 0x50, 0x4E, 0x47]);
                // GBK 文件（不是合法 UTF-8，应自动回退 GBK 解码）
                File.WriteAllBytes(Path.Combine(mentionDir, "gbk.txt"), [0xD6, 0xD0, 0xCE, 0xC4]); // 「中文」

                // ① 裸路径：注入内容 + 占位替换 + 相对路径
                var m1 = FileMention.ExtractAndLoad("请解释 @a.txt 的作用", mentionDir);
                var okBasic = m1.Files.Count == 1
                    && m1.Files[0].RelativePath == "a.txt"
                    && m1.Text.Contains("[文件 1：")
                    && m1.Text.Contains("<agent-file path=\"a.txt\">")
                    && m1.Text.Contains("hello 世界")
                    && m1.Text.Contains("</agent-file>")
                    && !m1.Text.Contains("@a.txt");
                Console.WriteLine($"  裸路径注入/占位替换: {okBasic} → {(okBasic ? "OK" : "FAIL")}");

                // ② 子目录 + 带引号含空格 + GBK 解码
                var m2 = FileMention.ExtractAndLoad("@sub/b.cs 和 @\"my file.txt\"", mentionDir);
                var m3 = FileMention.ExtractAndLoad("看看 @gbk.txt", mentionDir);
                var okPaths = m2.Files.Count == 2
                    && m2.Files[0].RelativePath == "sub/b.cs"
                    && m2.Files[1].RelativePath == "my file.txt"
                    && m2.Text.Contains("class B { }") && m2.Text.Contains("spaced")
                    && m3.Files.Count == 1 && m3.Text.Contains("中文");
                Console.WriteLine($"  子目录/引号空格/GBK: {okPaths} → {(okPaths ? "OK" : "FAIL")}");

                // ③ 去重（同一文件只注入一次）、邮件/图片/不存在的裸词不误判
                var dup = FileMention.ExtractAndLoad("@a.txt 再 @a.txt", mentionDir);
                var email = FileMention.ExtractAndLoad("联系 a@b.com 谢谢", mentionDir);
                var image = FileMention.ExtractAndLoad("@fake.png", mentionDir);
                var bare = FileMention.ExtractAndLoad("@note", mentionDir);
                var okEdge = dup.Files.Count == 1
                          && dup.Text.Split("[文件 1：").Length - 1 == 2
                          && email.Files.Count == 0 && email.Text == "联系 a@b.com 谢谢"
                          && image.Files.Count == 0
                          && bare.Files.Count == 0 && bare.Warnings.Count == 0;
                Console.WriteLine($"  去重/邮件/图片/裸词: {okEdge} → {(okEdge ? "OK" : "FAIL")}");

                // ④ 缺失路径（带分隔符）给出提示；单文件与总长度上限触发截断
                var missing = FileMention.ExtractAndLoad("@sub/nope.cs", mentionDir);
                var truncated = FileMention.ExtractAndLoad("@big.txt", mentionDir, maxCharsPerFile: 100);
                var limited = FileMention.ExtractAndLoad("@a.txt @sub/b.cs", mentionDir, maxFiles: 1);
                var okLimits = missing.Files.Count == 0 && missing.Warnings.Count == 1
                            && truncated.Files.Count == 1 && truncated.Files[0].Truncated
                            && truncated.Files[0].Chars == 100
                            && truncated.Text.Contains("已截断")
                            && limited.Files.Count == 1 && limited.Warnings.Count == 1;
                Console.WriteLine($"  缺失提示/截断/数量上限: {okLimits} → {(okLimits ? "OK" : "FAIL")}");

                var ok = okBasic && okPaths && okEdge && okLimits;
                Console.WriteLine($"  【测试 3.34】{(ok ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(mentionDir, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.35 会话导出与费用（/export、/cost）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.35】会话导出与费用（/export、/cost）");

            // ① Markdown 渲染：各类记录、工具参数/结果、截断、坏行跳过
            var bigResult = new string('x', 100);
            var markdown = SessionExporter.RenderMarkdown(
                [
                    "{\"role\":\"user\",\"ts\":\"2026-10-25T10:00:00\",\"content\":\"帮我看看\"}",
                    "{\"role\":\"assistant\",\"ts\":\"2026-10-25T10:00:05\",\"content\":\"好的\"}",
                    "{\"role\":\"tool_call\",\"ts\":\"2026-10-25T10:00:06\",\"plugin\":\"FileSystemPlugin\",\"function\":\"read_file\",\"arguments\":{\"path\":\"a.cs\"}}",
                    "{\"role\":\"tool_result\",\"ts\":\"2026-10-25T10:00:07\",\"plugin\":\"FileSystemPlugin\",\"function\":\"read_file\",\"result\":\"" + bigResult + "\"}",
                    "{\"role\":\"meta\",\"ts\":\"2026-10-25T10:00:08\",\"summary\":\"早期摘要\"}",
                    "not json",
                ],
                "test-session", new DateTime(2026, 10, 25, 12, 0, 0), maxToolResultChars: 20);
            var okMd = markdown.Contains("# 会话 test-session")
                && markdown.Contains("记录条数：5")
                && markdown.Contains("## 用户 `10:00:00`")
                && markdown.Contains("## 助手")
                && markdown.Contains("### 工具调用 `FileSystemPlugin.read_file`")
                && markdown.Contains("\"path\":\"a.cs\"")
                && markdown.Contains("### 工具结果 `FileSystemPlugin.read_file`")
                && markdown.Contains("已截断：原长 100 字符")
                && markdown.Contains("## 会话摘要")
                && markdown.Contains("早期摘要")
                && !markdown.Contains("not json");
            Console.WriteLine($"  Markdown 渲染（记录/截断/坏行跳过）: {okMd} → {(okMd ? "OK" : "FAIL")}");

            // ② 真实导出：Markdown 落盘 + JSONL 复制 + 拒绝覆盖在用会话文件
            var exportDir = Path.Combine(Path.GetTempPath(), "skagent-export-" + Guid.NewGuid().ToString("N"));
            var okExport = false;
            try
            {
                var store = new SessionStore(exportDir);
                store.AppendUser("你好");
                store.AppendAssistant("收到");

                var mdPath = Path.Combine(exportDir, "out.md");
                var exported = store.ExportMarkdown(mdPath, out var mdMsg);
                var mdText = File.Exists(mdPath) ? File.ReadAllText(mdPath) : "";
                var jsonlPath = Path.Combine(exportDir, "backup.jsonl");
                var copied = store.ExportJsonl(jsonlPath, out var jsonlMsg);
                var samePath = store.ExportJsonl(Path.Combine(exportDir, store.SessionId + ".jsonl"), out var sameMsg);

                okExport = exported == Path.GetFullPath(mdPath) && mdMsg.Contains("已导出 2 条记录")
                    && mdText.Contains("## 用户") && mdText.Contains("收到")
                    && copied == Path.GetFullPath(jsonlPath) && File.Exists(jsonlPath)
                    && jsonlMsg.Contains("已复制")
                    && samePath is null && sameMsg.Contains("已取消");
                Console.WriteLine($"  Markdown/JSONL 导出与覆盖保护: {okExport} → {(okExport ? "OK" : "FAIL")}");
            }
            finally
            {
                try { Directory.Delete(exportDir, recursive: true); } catch { }
            }

            // ③ /cost 报告：分模型、已配置单价显示金额、未配置单价明确标注
            var costTotal = new TokenUsage(1000, 500, 200, 0, 3);
            var byModel = new Dictionary<string, TokenUsage>(StringComparer.OrdinalIgnoreCase)
            {
                ["cheap"] = new(1000, 500, 200, 0, 3),
                ["nopricing"] = new(10, 10, 0, 0, 1),
            };
            ModelPricing? Pricing(string model) => model.Equals("cheap", StringComparison.OrdinalIgnoreCase)
                ? new ModelPricing { InputPerMillion = 1m, OutputPerMillion = 2m, CachedInputPerMillion = 0.5m }
                : null;
            var report = AgentService.FormatCostReport(costTotal, byModel, Pricing, new TokenUsage(100, 50, 0, 0, 1), "cheap");
            var emptyReport = AgentService.FormatCostReport(
                TokenUsage.Zero, new Dictionary<string, TokenUsage>(), _ => null, TokenUsage.Zero, "");
            // 全部模型都没单价时：给出可直接粘贴的 ModelPricing 骨架（按本会话真实出现过的模型名），
            // 而不是一句泛泛的「去填输入/输出单价」；有已配置模型时不打骨架，避免噪音。
            var unpricedReport = AgentService.FormatCostReport(costTotal, byModel, _ => null, TokenUsage.Zero, "");
            var okCostHint = !report.Contains("InputPerMillion")
                && unpricedReport.Contains("\"ModelPricing\": {")
                && unpricedReport.Contains("\"cheap\"") && unpricedReport.Contains("\"nopricing\"")
                && unpricedReport.Contains("InputPerMillion") && unpricedReport.Contains("OutputPerMillion");
            var okCost = report.Contains("累计") && report.Contains("请求次数")
                && report.Contains("cheap") && report.Contains("nopricing")
                && report.Contains("未配置单价") && report.Contains("$")
                && report.Contains("按 ModelPricing") && report.Contains("最近请求")
                && emptyReport.Contains("暂无数据") && okCostHint;
            Console.WriteLine($"  /cost 报告（分模型/未配置单价/空用量/配置骨架）: {okCost} → {(okCost ? "OK" : "FAIL")}");

            // ④ 命令候选里有 /export 与 /cost
            var okCmd = InputBuffer.CommandDefinitions.Any(c => c.Command == "/export")
                     && InputBuffer.CommandDefinitions.Any(c => c.Command == "/cost");
            Console.WriteLine($"  命令候选含 /export 与 /cost: {okCmd} → {(okCmd ? "OK" : "FAIL")}");

            var ok = okMd && okExport && okCost && okCmd;
            Console.WriteLine($"  【测试 3.35】{(ok ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.36 /init 项目约定生成（ProjectInitializer）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.36】/init 项目约定生成");

            var initDir = Path.Combine(Path.GetTempPath(), "skagent-init-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(initDir, "src"));
            Directory.CreateDirectory(Path.Combine(initDir, "bin"));
            Directory.CreateDirectory(Path.Combine(initDir, "node_modules"));
            try
            {
                File.WriteAllText(Path.Combine(initDir, "src", "a.cs"), "class A{}");
                File.WriteAllText(Path.Combine(initDir, "src", "b.cs"), "class B{}");
                File.WriteAllText(Path.Combine(initDir, "app.csproj"), "<Project/>");
                File.WriteAllText(Path.Combine(initDir, "README.md"), "# demo");
                File.WriteAllText(Path.Combine(initDir, "bin", "x.dll"), "x");
                File.WriteAllText(Path.Combine(initDir, "node_modules", "y.js"), "y");

                // ① 探测：含源码与清单，跳过构建产物/依赖，统计扩展名
                var probe = ProjectInitializer.BuildProbe(initDir);
                var okProbe = probe.Contains("src/") && probe.Contains("a.cs") && probe.Contains("app.csproj")
                    && !probe.Contains("node_modules") && !probe.Contains("x.dll")
                    && probe.Contains("【清单与文档】") && probe.Contains("【文件类型统计】")
                    && probe.Contains(".cs: 2");
                Console.WriteLine($"  探测（含源码/跳依赖/统计）: {okProbe} → {(okProbe ? "OK" : "FAIL")}");

                // ② 目标优先级：默认 CLAUDE.md；有 AGENTS.md 用它；两者都有优先 CLAUDE.md
                var t0 = ProjectInitializer.ResolveTarget(initDir);
                File.WriteAllText(Path.Combine(initDir, "AGENTS.md"), "agents");
                var t1 = ProjectInitializer.ResolveTarget(initDir);
                File.WriteAllText(Path.Combine(initDir, "CLAUDE.md"), "claude");
                var t2 = ProjectInitializer.ResolveTarget(initDir);
                var okTarget = !t0.Exists && Path.GetFileName(t0.Path) == "CLAUDE.md"
                    && t1.Exists && Path.GetFileName(t1.Path) == "AGENTS.md"
                    && t2.Exists && Path.GetFileName(t2.Path) == "CLAUDE.md";
                Console.WriteLine($"  目标文件优先级: {okTarget} → {(okTarget ? "OK" : "FAIL")}");

                // ③ 兜底骨架：固定结构 + 只放探测结果
                var fallback = ProjectInitializer.BuildFallback("demo", probe);
                var okFallback = fallback.Contains("# demo") && fallback.Contains("## 项目概览")
                    && fallback.Contains("## 常用命令") && fallback.Contains("## 架构要点")
                    && fallback.Contains("## 注意事项") && fallback.Contains("src/")
                    && fallback.Contains("待补充");
                Console.WriteLine($"  兜底骨架结构: {okFallback} → {(okFallback ? "OK" : "FAIL")}");

                // ④ 生成提示强调「不编造」；命令候选里有 /init
                var okPrompt = ProjectInitializer.GeneratorSystemPrompt.Contains("绝不编造")
                    && ProjectInitializer.GeneratorSystemPrompt.Contains("CLAUDE.md");
                var okCmd = InputBuffer.MatchCommands("/init").Any(c => c.Command == "/init");
                Console.WriteLine($"  生成提示约束 / 命令候选: {okPrompt && okCmd} → {(okPrompt && okCmd ? "OK" : "FAIL")}");

                var ok = okProbe && okTarget && okFallback && okPrompt && okCmd;
                Console.WriteLine($"  【测试 3.36】{(ok ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(initDir, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.37 命名子代理（AgentDefinitionStore + SubagentPlugin 解析）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.37】命名子代理定义（.claude/agents 兼容）");

            var agentsDir = Path.Combine(Path.GetTempPath(), "skagent-agents-" + Guid.NewGuid().ToString("N"));
            var agentsDir2 = Path.Combine(Path.GetTempPath(), "skagent-agents2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(agentsDir);
            Directory.CreateDirectory(agentsDir2);
            try
            {
                // ① 标准格式：frontmatter 字段解析 + tools 归一化（剥 Plugin. 前缀）
                var std = AgentDefinitionStore.Parse(Path.Combine(agentsDir, "reviewer.md"), """
                    ---
                    name: reviewer
                    description: 只读代码评审
                    tools: read_file, FileSystemPlugin.grep, glob
                    model: m-fast
                    ---
                    你是严格的评审员。
                    """);
                var okStd = std is not null
                    && std.Name == "reviewer" && std.Description == "只读代码评审"
                    && std.Tools.SequenceEqual(["read_file", "grep", "glob"])
                    && std.Model == "m-fast"
                    && std.SystemPrompt.Contains("你是严格的评审员");
                Console.WriteLine($"  标准字段（含 tools 归一化/model）: {okStd} → {(okStd ? "OK" : "FAIL")}");

                // ② 块列表 / 通配 / 缺省名字 / 非法与空正文跳过
                var block = AgentDefinitionStore.Parse(Path.Combine(agentsDir, "block.md"), """
                    ---
                    description: 块列表
                    tools:
                      - read_file
                      - run_command
                    ---
                    做活。
                    """);
                var star = AgentDefinitionStore.Parse(Path.Combine(agentsDir, "star.md"), """
                    ---
                    name: star
                    description: 不限工具
                    tools: *
                    ---
                    任意工具。
                    """);
                var noName = AgentDefinitionStore.Parse(Path.Combine(agentsDir, "fallback-name.md"), """
                    ---
                    description: 用文件名
                    ---
                    正文。
                    """);
                var badName = AgentDefinitionStore.Parse(Path.Combine(agentsDir, "bad.md"), """
                    ---
                    name: bad/name
                    ---
                    正文。
                    """);
                var emptyBody = AgentDefinitionStore.Parse(Path.Combine(agentsDir, "empty.md"), "---\nname: empty\n---\n");
                var okForms = block is not null && block.Tools.SequenceEqual(["read_file", "run_command"])
                    && star is not null && star.Tools.Count == 0
                    && noName is not null && noName.Name == "fallback-name"
                    && badName is null && emptyBody is null;
                Console.WriteLine($"  块列表/通配/缺省名/非法跳过: {okForms} → {(okForms ? "OK" : "FAIL")}");

                // ③ 多目录加载：先加载的优先，同名不覆盖
                File.WriteAllText(Path.Combine(agentsDir, "dup.md"), "---\nname: dup\n---\n第一份");
                File.WriteAllText(Path.Combine(agentsDir2, "dup.md"), "---\nname: dup\n---\n第二份");
                File.WriteAllText(Path.Combine(agentsDir2, "only2.md"), "---\nname: only2\n---\n只在第二份");
                var loaded = AgentDefinitionStore.Load([agentsDir, agentsDir2]);
                var dup = loaded.FirstOrDefault(a => a.Name == "dup");
                var okLoad = dup is not null && dup.SystemPrompt == "第一份"
                    && loaded.Any(a => a.Name == "only2")
                    && loaded.Count(a => a.Name == "dup") == 1;
                Console.WriteLine($"  多目录加载（同名先到先得）: {okLoad} → {(okLoad ? "OK" : "FAIL")}");

                // ④ 委派解析：找到/未找到（错误里列可用项）/未指定；提示合并顺序
                var plugin = new SubagentPlugin(new ToolRegistry(), OfflineChat, () => null, agentsProvider: () => loaded);
                var (hit, hitErr) = plugin.ResolveAgent(" DUP ");
                var (miss, missErr) = plugin.ResolveAgent("nobody");
                var (none, noneErr) = plugin.ResolveAgent(null);
                var okResolve = hit is not null && hit.Name == "dup" && hitErr is null
                    && miss is null && missErr is not null
                    && missErr.Contains("未找到") && missErr.Contains("dup") && missErr.Contains("only2")
                    && none is null && noneErr is null
                    && SubagentPlugin.CombinePrompt(hit, null) == hit!.SystemPrompt
                    && SubagentPlugin.CombinePrompt(null, "附加") == "附加"
                    && SubagentPlugin.CombinePrompt(hit, "附加")!.StartsWith(hit.SystemPrompt)
                    && SubagentPlugin.CombinePrompt(hit, "附加")!.EndsWith("附加");
                Console.WriteLine($"  委派解析与提示合并: {okResolve} → {(okResolve ? "OK" : "FAIL")}");

                // ⑤ 系统提示清单格式 + 命令候选
                var listText = AgentDefinitionStore.FormatList(loaded);
                var okList = listText.Contains("dup") && listText.Contains("only2")
                    && AgentDefinitionStore.FormatList([]) == ""
                    && InputBuffer.MatchCommands("/agents").Any(c => c.Command == "/agents");
                Console.WriteLine($"  清单格式 / 命令候选: {okList} → {(okList ? "OK" : "FAIL")}");

                var ok = okStd && okForms && okLoad && okResolve && okList;
                Console.WriteLine($"  【测试 3.37】{(ok ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(agentsDir, recursive: true); } catch { }
                try { Directory.Delete(agentsDir2, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.38 权限持久化（PermissionStore + ToolPolicy.ResetRules）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.38】工具权限持久化（/permissions）");

            var permDir = Path.Combine(Path.GetTempPath(), "skagent-perm-" + Guid.NewGuid().ToString("N"));
            var permFile = Path.Combine(permDir, "permissions.json");
            try
            {
                // ① 保存 / 读取往返；缺省与损坏文件退化为空规则
                var rules = new PermissionStore.PermissionRules(["read_file", "grep"], ["run_command"]);
                var saved = PermissionStore.Save(permFile, rules);
                var loaded = PermissionStore.Load(permFile);
                var missing = PermissionStore.Load(Path.Combine(permDir, "nope.json"));
                File.WriteAllText(Path.Combine(permDir, "broken.json"), "{ not json");
                var broken = PermissionStore.Load(Path.Combine(permDir, "broken.json"));
                var okRoundTrip = saved && File.Exists(permFile)
                    && loaded.Allowed.SequenceEqual(["read_file", "grep"])
                    && loaded.Denied.SequenceEqual(["run_command"])
                    && missing.Allowed.Count == 0 && missing.Denied.Count == 0
                    && broken.Allowed.Count == 0 && broken.Denied.Count == 0;
                Console.WriteLine($"  保存/读取往返与坏文件退化: {okRoundTrip} → {(okRoundTrip ? "OK" : "FAIL")}");

                // ② 合并：配置基线 + 持久化增量，去重且大小写不敏感
                var (mergedAllow, mergedDeny) = PermissionStore.Merge(
                    ["Read_File", "grep"], ["run_command"],
                    new PermissionStore.PermissionRules(["grep", "glob"], ["RUN_COMMAND", "write_file"]));
                var okMerge = mergedAllow.SequenceEqual(["Read_File", "grep", "glob"])
                    && mergedDeny.SequenceEqual(["run_command", "write_file"]);
                Console.WriteLine($"  配置+持久化合并去重: {okMerge} → {(okMerge ? "OK" : "FAIL")}");

                // ③ 增删规则：Add 去重、Remove 大小写不敏感、Plugin. 前缀被剥掉
                var baseList = new[] { "read_file", "grep" };
                var added = PermissionStore.Add(baseList, "FileSystemPlugin.GREP");
                var addedNew = PermissionStore.Add(baseList, "glob");
                var removed = PermissionStore.Remove(baseList, "READ_FILE");
                var okEdit = added.SequenceEqual(["read_file", "grep"])
                    && addedNew.SequenceEqual(["read_file", "grep", "glob"])
                    && removed.SequenceEqual(["grep"]);
                Console.WriteLine($"  增删规则（去重/剥前缀/大小写）: {okEdit} → {(okEdit ? "OK" : "FAIL")}");

                // ④ 运行时改写策略：ResetRules 就地生效，黑名单优先，重置后恢复
                var policy = new ToolPolicy(null, null);
                var unrestrictedBefore = policy.IsAllowed("run_command", out _);
                policy.ResetRules(["read_file"], ["run_command"]);
                var allowOk = policy.IsAllowed("read_file", out _);
                var denyWins = !policy.IsAllowed("run_command", out var denyMsg) && denyMsg.Contains("禁用清单");
                var notListed = !policy.IsAllowed("grep", out var listMsg) && listMsg.Contains("允许清单");
                policy.ResetRules(null, null);
                var restored = policy.IsAllowed("run_command", out _) && policy.IsAllowed("grep", out _);
                var okPolicy = unrestrictedBefore && allowOk && denyWins && notListed && restored;
                Console.WriteLine($"  策略就地改写与恢复: {okPolicy} → {(okPolicy ? "OK" : "FAIL")}");

                // ⑤ 子命令解析 + 命令候选
                var p0 = AgentService.ParsePermissionCommand("");
                var pAllow = AgentService.ParsePermissionCommand(" allow  FileSystemPlugin.read_file ");
                var pClear = AgentService.ParsePermissionCommand("CLEAR");
                var pUnknown = AgentService.ParsePermissionCommand("weird x");
                var okParse = p0 is null
                    && pAllow is { Action: "allow", Tool: "FileSystemPlugin.read_file" }
                    && pClear is { Action: "clear", Tool: "" }
                    && pUnknown is { Action: "unknown", Tool: "weird x" }
                    && InputBuffer.MatchCommands("/perm").Any(c => c.Command == "/permissions");
                Console.WriteLine($"  子命令解析 / 命令候选: {okParse} → {(okParse ? "OK" : "FAIL")}");

                var ok = okRoundTrip && okMerge && okEdit && okPolicy && okParse;
                Console.WriteLine($"  【测试 3.38】{(ok ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(permDir, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.39 钩子持久化（HookStore + ToolHookRunner.Reset）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.39】工具钩子管理（/hooks）");

            var hookDir = Path.Combine(Path.GetTempPath(), "skagent-hook-" + Guid.NewGuid().ToString("N"));
            var hookFile = Path.Combine(hookDir, "hooks.json");
            try
            {
                // ① 保存 / 读取往返；缺省、损坏、非法条目都只跳过
                var rules = new List<HookStore.HookRule>
                {
                    HookStore.TryCreate("preToolUse", "write_file|edit_file", "echo pre", 5)!,
                    HookStore.TryCreate("post", "*", "echo post", 0)!,
                };
                var hookSaved = HookStore.Save(hookFile, rules);
                var hookLoaded = HookStore.Load(hookFile);
                var hookMissing = HookStore.Load(Path.Combine(hookDir, "nope.json"));
                File.WriteAllText(Path.Combine(hookDir, "broken.json"), "{ not json");
                var hookBroken = HookStore.Load(Path.Combine(hookDir, "broken.json"));
                File.WriteAllText(Path.Combine(hookDir, "partial.json"),
                    "{\"version\":1,\"hooks\":[{\"event\":\"nope\",\"matcher\":\".*\",\"command\":\"x\"},{\"event\":\"pre\",\"matcher\":\"[\",\"command\":\"x\"}]}");
                var hookPartial = HookStore.Load(Path.Combine(hookDir, "partial.json"));
                var okHookRoundTrip = hookSaved && File.Exists(hookFile)
                    && hookLoaded.Count == 2
                    && hookLoaded[0] is { Event: "preToolUse", Matcher: "write_file|edit_file", Command: "echo pre", TimeoutSeconds: 5 }
                    && hookLoaded[1] is { Event: "postToolUse", Matcher: ".*", TimeoutSeconds: 30 } // 0 → 默认 30
                    && hookMissing.Count == 0 && hookBroken.Count == 0 && hookPartial.Count == 0;
                Console.WriteLine($"  保存/读取往返与坏文件退化: {okHookRoundTrip} → {(okHookRoundTrip ? "OK" : "FAIL")}");

                // ② 校验与归一化：事件别名、matcher 通配、非法正则、空命令、超时夹取
                var hPre = HookStore.TryCreate("pretooluse", "", "cmd", 10);
                var hPost = HookStore.TryCreate("POST", "all", "cmd", 999);
                var hBadEvent = HookStore.TryCreate("during", ".*", "cmd");
                var hBadRegex = HookStore.TryCreate("pre", "[", "cmd");
                var hEmptyCmd = HookStore.TryCreate("pre", ".*", "   ");
                var okHookCreate = hPre is { Event: "preToolUse", Matcher: ".*", TimeoutSeconds: 10 }
                    && hPost is { Event: "postToolUse", Matcher: ".*", TimeoutSeconds: 300 }
                    && hBadEvent is null && hBadRegex is null && hEmptyCmd is null
                    && HookStore.NormalizeEvent("pre") == "preToolUse"
                    && HookStore.NormalizeEvent("posttooluse") == "postToolUse"
                    && HookStore.NormalizeEvent("other") == "";
                Console.WriteLine($"  事件归一化与校验: {okHookCreate} → {(okHookCreate ? "OK" : "FAIL")}");

                // ③ 子命令解析：空/未知/add/remove/clear/test + 命令候选
                var c0 = HookStore.ParseCommand("");
                var cAdd = HookStore.ParseCommand(" ADD  pre .* echo hi ");
                var cRemove = HookStore.ParseCommand("remove 2");
                var cUnknown = HookStore.ParseCommand("weird x");
                var addOk = HookStore.ParseAdd("pre write_file echo 写文件了");
                var addBad = HookStore.ParseAdd("during x cmd");
                var addShort = HookStore.ParseAdd("pre .*");
                var okHookParse = c0 is null
                    && cAdd is { Action: "add", Args: "pre .* echo hi" }
                    && cRemove is { Action: "remove", Args: "2" }
                    && cUnknown is { Action: "unknown", Args: "weird x" }
                    && addOk.Rule is { Event: "preToolUse", Matcher: "write_file", Command: "echo 写文件了" } && addOk.Error is null
                    && addBad.Rule is null && addBad.Error!.Contains("未知事件")
                    && addShort.Rule is null && addShort.Error!.Contains("用法")
                    && InputBuffer.MatchCommands("/hook").Any(c => c.Command == "/hooks");
                Console.WriteLine($"  子命令解析 / 命令候选: {okHookParse} → {(okHookParse ? "OK" : "FAIL")}");

                // ④ 热更新：Reset 就地重建（引用不变）、匹配与快照、清空后失效、非法条目跳过
                var runner = new ToolHookRunner(null, hookDir);
                var emptyBefore = !runner.HasHooks;
                runner.Reset(new[]
                {
                    new ToolHookConfig { Event = "preToolUse", Matcher = "write_file|edit_file", Command = "echo pre", TimeoutSeconds = 7 },
                    new ToolHookConfig { Event = "postToolUse", Matcher = ".*", Command = "echo post" },
                    new ToolHookConfig { Event = "preToolUse", Matcher = "[", Command = "echo bad" }, // 非法正则：跳过
                });
                var snapshot = runner.Snapshot();
                var reloaded = emptyBefore && runner.HasHooks && runner.PreCount == 1 && runner.PostCount == 1
                    && runner.PreMatches("write_file") && !runner.PreMatches("read_file")
                    && runner.PostMatches("read_file")
                    && snapshot.Count == 2 && snapshot[0] is { Event: "preToolUse", TimeoutSeconds: 7 };
                runner.Reset(null);
                var cleared = !runner.HasHooks && runner.PreCount == 0 && runner.PostCount == 0;
                var okHookReload = reloaded && cleared;
                Console.WriteLine($"  热更新就地生效与清空: {okHookReload} → {(okHookReload ? "OK" : "FAIL")}");

                var okHook = okHookRoundTrip && okHookCreate && okHookParse && okHookReload;
                Console.WriteLine($"  【测试 3.39】{(okHook ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(hookDir, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.40 环境自检（EnvironmentDoctor / /doctor）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.40】环境自检（/doctor）");

            var docDir = Path.Combine(Path.GetTempPath(), "skagent-doctor-" + Guid.NewGuid().ToString("N"));
            try
            {
                var work = Path.Combine(docDir, "work");
                Directory.CreateDirectory(work);
                string Mk(string name)
                {
                    var p = Path.Combine(docDir, name);
                    Directory.CreateDirectory(p);
                    return p;
                }
                var ctx = new DoctorContext(
                    work, Mk("tmp"), Mk("sessions"), Mk("skills"), Mk("tools"),
                    Mk("knowledge"), Mk("commands"), Mk("agents"),
                    "test-model", "http://127.0.0.1:8318/v1", "sk-test", 60000);

                DoctorCheck? Find(IEnumerable<DoctorCheck> list, string name)
                    => list.FirstOrDefault(c => c.Name == name);

                // ① 全绿场景：目录可写、配置完整、无项目约定时 SKIP
                var checks = EnvironmentDoctor.RunLocal(ctx);
                var okLocal = Find(checks, "可操作目录")?.Status == DoctorStatus.Ok
                    && Find(checks, "临时脚本目录")?.Status == DoctorStatus.Ok
                    && Find(checks, "会话目录")?.Status == DoctorStatus.Ok
                    && Find(checks, "资源目录")?.Status == DoctorStatus.Ok
                    && Find(checks, "模型配置") is { Status: DoctorStatus.Ok, Detail: "test-model" }
                    && Find(checks, "网关地址")?.Status == DoctorStatus.Ok
                    && Find(checks, "API Key")?.Status == DoctorStatus.Ok
                    && Find(checks, "上下文阈值")?.Status == DoctorStatus.Ok
                    && Find(checks, "项目约定")?.Status == DoctorStatus.Skip
                    && !EnvironmentDoctor.HasFailure(checks);
                File.WriteAllText(Path.Combine(work, "CLAUDE.md"), "# 约定");
                var withConventions = Find(EnvironmentDoctor.RunLocal(ctx), "项目约定");
                okLocal = okLocal && withConventions is { Status: DoctorStatus.Ok }
                    && withConventions.Detail.EndsWith("CLAUDE.md");
                Console.WriteLine($"  正常环境逐项判定: {okLocal} → {(okLocal ? "OK" : "FAIL")}");

                // ② 异常配置降级：模型/地址 FAIL，上下文过小与资源缺失 WARN
                var badCtx = ctx with
                {
                    Model = " ",
                    BaseUrl = "not-a-url",
                    MaxContextTokens = 100,
                    SkillsDir = Path.Combine(docDir, "missing-skills"),
                    ApiKey = "",
                };
                var bad = EnvironmentDoctor.RunLocal(badCtx);
                var okDegrade = Find(bad, "模型配置")?.Status == DoctorStatus.Fail
                    && Find(bad, "网关地址")?.Status == DoctorStatus.Fail
                    && Find(bad, "上下文阈值")?.Status == DoctorStatus.Warn
                    && Find(bad, "API Key")?.Status == DoctorStatus.Warn
                    && Find(bad, "资源目录")?.Status == DoctorStatus.Warn
                    && Find(bad, "资源目录")!.Detail.Contains("技能")
                    && EnvironmentDoctor.HasFailure(bad);
                Console.WriteLine($"  异常配置降级判定: {okDegrade} → {(okDegrade ? "OK" : "FAIL")}");

                // ③ 目录可写探测：正常目录 true；拿文件当目录 false
                var writable = EnvironmentDoctor.IsWritable(Path.Combine(docDir, "probe-dir"));
                var blocker = Path.Combine(docDir, "blocker.txt");
                File.WriteAllText(blocker, "x");
                var notWritable = EnvironmentDoctor.IsWritable(Path.Combine(blocker, "sub"));
                var okWritable = writable && !notWritable && !EnvironmentDoctor.IsWritable("");
                Console.WriteLine($"  目录可写探测: {okWritable} → {(okWritable ? "OK" : "FAIL")}");

                // ④ 汇总/分级/网关失败降级（不可达端口）
                var okSummary = EnvironmentDoctor.Label(DoctorStatus.Fail) == "失败"
                    && EnvironmentDoctor.Summarize(bad).Contains("失败")
                    && EnvironmentDoctor.Summarize(bad).Contains("请先修复")
                    && !EnvironmentDoctor.Summarize(checks).Contains("请先修复")
                    && !EnvironmentDoctor.HasFailure(checks);
                var gateway = await EnvironmentDoctor.CheckGatewayAsync("http://127.0.0.1:1/v1", "", timeoutSeconds: 1);
                var badGatewayCheck = await EnvironmentDoctor.CheckGatewayAsync("not-a-url", "", timeoutSeconds: 1);
                var okGateway = gateway.Status == DoctorStatus.Fail
                    && gateway.Detail.Contains("连接失败")
                    && badGatewayCheck.Status == DoctorStatus.Fail
                    && badGatewayCheck.Detail.Contains("地址无效");
                Console.WriteLine($"  汇总与网关降级: {okSummary && okGateway} → {(okSummary && okGateway ? "OK" : "FAIL")}");

                // ⑤ 命令候选
                var okDoctorCmd = InputBuffer.MatchCommands("/doct").Any(c => c.Command == "/doctor");
                Console.WriteLine($"  命令候选: {okDoctorCmd} → {(okDoctorCmd ? "OK" : "FAIL")}");

                var okDoctor = okLocal && okDegrade && okWritable && okSummary && okGateway && okDoctorCmd;
                Console.WriteLine($"  【测试 3.40】{(okDoctor ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(docDir, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.41 多目录访问（FileSystemPlugin 多根并集 / /add-dir）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.41】多目录访问（/add-dir）");

            var dirRoot = Path.Combine(Path.GetTempPath(), "skagent-adddir-" + Guid.NewGuid().ToString("N"));
            try
            {
                var baseDir = Path.Combine(dirRoot, "base");
                var extraDir = Path.Combine(dirRoot, "extra");
                var subDir = Path.Combine(extraDir, "sub");
                var outsideDir = Path.Combine(dirRoot, "outside");
                foreach (var d in new[] { baseDir, extraDir, subDir, outsideDir })
                    Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(extraDir, "a.txt"), "hello-extra");
                File.WriteAllText(Path.Combine(outsideDir, "b.txt"), "should-stay-blocked");

                var plugin = new FileSystemPlugin(baseDir, approveChanges: false);

                // ① 默认边界：基础目录之外读写被拒
                var blockedBefore = false;
                try { plugin.ReadFile(Path.Combine(extraDir, "a.txt")); }
                catch (UnauthorizedAccessException) { blockedBefore = true; }
                Console.WriteLine($"  默认边界拦截外部路径: {blockedBefore} → {(blockedBefore ? "OK" : "FAIL")}");

                // ② 添加额外目录后读写放行，其它目录仍被拒
                var (addOk, addMsg) = plugin.AddRoot(extraDir);
                var readAfter = plugin.ReadFile(Path.Combine(extraDir, "a.txt"));
                var stillBlocked = false;
                try { plugin.ReadFile(Path.Combine(outsideDir, "b.txt")); }
                catch (UnauthorizedAccessException) { stillBlocked = true; }
                var okExtend = addOk && addMsg == Path.GetFullPath(extraDir)
                    && readAfter == "hello-extra"
                    && plugin.ExtraRoots.Count == 1
                    && plugin.Roots.Count == 2
                    && stillBlocked;
                Console.WriteLine($"  新增目录后按并集放行: {okExtend} → {(okExtend ? "OK" : "FAIL")}");

                // ③ 重复/被覆盖/不存在/空路径都被拒绝，且不改变根清单
                var dupInside = plugin.AddRoot(subDir);              // 已被 extraDir 覆盖
                var dupSame = plugin.AddRoot(extraDir);              // 重复添加
                var missing = plugin.AddRoot(Path.Combine(dirRoot, "nope"));
                var empty = plugin.AddRoot("   ");
                var okReject = !dupInside.Success && dupInside.Message.Contains("已在可访问范围内")
                    && !dupSame.Success
                    && !missing.Success && missing.Message.Contains("目录不存在")
                    && !empty.Success
                    && plugin.ExtraRoots.Count == 1;
                Console.WriteLine($"  重复/嵌套/缺失路径拒绝: {okReject} → {(okReject ? "OK" : "FAIL")}");

                // ④ 移除与清空：基础目录不可移除；移除后重新拦截；Clear 只留基础目录
                var removeBase = plugin.RemoveRoot(baseDir);
                var removeExtra = plugin.RemoveRoot(extraDir);
                var reblocked = false;
                try { plugin.ReadFile(Path.Combine(extraDir, "a.txt")); }
                catch (UnauthorizedAccessException) { reblocked = true; }
                plugin.AddRoot(extraDir);
                var cleared = plugin.ClearExtraRoots();
                var okRemove = !removeBase.Success && removeBase.Message.Contains("基础目录")
                    && removeExtra.Success && reblocked
                    && cleared == 1 && plugin.ExtraRoots.Count == 0 && plugin.Roots.Count == 1;
                Console.WriteLine($"  移除/清空恢复边界: {okRemove} → {(okRemove ? "OK" : "FAIL")}");

                // ⑤ 基础目录本身（"."）不再因尾部分隔符误判；相对路径仍以基础目录为基准
                File.WriteAllText(Path.Combine(baseDir, "rel.txt"), "rel-content");
                var dotRead = plugin.ReadFile(".");
                var relRead = plugin.ReadFile("rel.txt");
                // 基础目录是目录不是文件：文案要说清真实原因（此前一律报「文件不存在」）
                var okRelative = dotRead.StartsWith("路径是目录，不能当文件用")
                    && relRead == "rel-content";
                Console.WriteLine($"  相对路径与基础目录边界: {okRelative} → {(okRelative ? "OK" : "FAIL")}");

                // ⑥ 命令候选
                var okAddDirCmd = InputBuffer.MatchCommands("/add-d").Any(c => c.Command == "/add-dir");
                Console.WriteLine($"  命令候选: {okAddDirCmd} → {(okAddDirCmd ? "OK" : "FAIL")}");

                var okAddDir = blockedBefore && okExtend && okReject && okRemove && okRelative && okAddDirCmd;
                Console.WriteLine($"  【测试 3.41】{(okAddDir ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(dirRoot, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.42 会话选择器（/resume 无参交互选择）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.42】会话选择器（/resume）");

            // ① 选项与 ID 一一对应、当前会话标记、末尾「取消」
            var sessions = new List<SessionStore.SessionInfo>
            {
                new("20260101-010101", "/tmp/a.jsonl", new DateTime(2026, 1, 1, 1, 1, 1), 3, "第一个会话"),
                new("20260102-020202", "/tmp/b.jsonl", new DateTime(2026, 1, 2, 2, 2, 2), 7, "第二个会话"),
                new("20260103-030303", "/tmp/c.jsonl", new DateTime(2026, 1, 3, 3, 3, 3), 12, "第三个会话"),
            };
            var (options, ids) = AgentService.BuildSessionChoices(sessions, "20260102-020202");
            var okChoices = options.Count == 4
                && options[^1] == "取消"
                && ids.Count == 3
                && ids.SequenceEqual(["20260101-010101", "20260102-020202", "20260103-030303"])
                && options[0].StartsWith(" ") && !options[0].StartsWith("*")
                && options[1].StartsWith("*")
                && options[2].StartsWith(" ")
                && options[1].Contains("20260102-020202") && options[1].Contains("7条")
                && options[1].Contains("01-02 02:02");
            Console.WriteLine($"  选项构造与当前标记: {okChoices} → {(okChoices ? "OK" : "FAIL")}");

            // ② 摘要截断与换行归一化；无会话时只剩「取消」
            var longSummary = new string('长', 50) + "\n第二行";
            var (longOptions, _) = AgentService.BuildSessionChoices(
                [new("x", "/tmp/x.jsonl", DateTime.MinValue, 1, longSummary)], null);
            var empty = AgentService.BuildSessionChoices([], null);
            var okSummary = longOptions[0].Contains("…")
                && !longOptions[0].Contains('\n')
                && longOptions[0].Contains("----")
                && empty.Options.Count == 1 && empty.Options[0] == "取消" && empty.Ids.Count == 0;
            Console.WriteLine($"  摘要截断与空清单: {okSummary} → {(okSummary ? "OK" : "FAIL")}");

            // ③ 命令候选仍命中 /resume
            var okResumeCmd = InputBuffer.MatchCommands("/resu").Any(c => c.Command == "/resume");
            Console.WriteLine($"  命令候选: {okResumeCmd} → {(okResumeCmd ? "OK" : "FAIL")}");

            var okResume = okChoices && okSummary && okResumeCmd;
            Console.WriteLine($"  【测试 3.42】{(okResume ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.43 分层设置（.skagent/settings.json 优先，.claude 仅兼容读）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.43】分层设置（.skagent 优先 / .claude 兼容读）");

            // ① 只覆盖写了的字段：未出现的字段保持基线值
            var layered = new AgentSettings
            {
                Model = "base-model",
                ApiKey = "base-key",
                ReadOnlyMode = false,
                ApprovalMode = "ask",
                MaxContextTokens = 60000,
                AllowedTools = ["read_file"],
            };
            var projectLayer = SettingsLayers.ApplyJson(layered, "/w/.claude/settings.json",
                """{"Model":"proj-model","ReadOnlyMode":true}""");
            var okOverride = projectLayer.Exists && projectLayer.Error is null
                && projectLayer.Applied.Count == 2
                && projectLayer.Applied.Contains("Model") && projectLayer.Applied.Contains("ReadOnlyMode")
                && layered.Model == "proj-model" && layered.ReadOnlyMode
                && layered.ApiKey == "base-key"           // 未写 → 保持基线
                && layered.ApprovalMode == "ask"
                && layered.MaxContextTokens == 60000
                && layered.AllowedTools.SequenceEqual(["read_file"]); // 未写 → 不动
            Console.WriteLine($"  仅覆盖已写字段: {okOverride} → {(okOverride ? "OK" : "FAIL")}");

            // ② 兼容 { "AgentSettings": {...} } 包裹；未知字段忽略；类型不符只忽略该字段
            //    （ProjectRoot 已彻底移除：工作目录只由启动时的 cwd 决定，任何设置层都改不动它）
            var wrappedSettings = new AgentSettings { Model = "base", TempDir = ".agent-tmp", MaxContextTokens = 60000 };
            var wrapped = SettingsLayers.ApplyJson(wrappedSettings, "/w/.claude/settings.json",
                """{"AgentSettings":{"Model":"wrapped","TempDir":".tmp2","ProjectRoot":"/elsewhere","NoSuchField":1,"MaxContextTokens":"lots"}}""");
            var okWrapped = wrappedSettings.Model == "wrapped"
                && wrappedSettings.TempDir == ".tmp2"
                && wrappedSettings.MaxContextTokens == 60000          // 类型不符 → 该字段保持基线
                && wrapped.Applied.SequenceEqual(["Model", "TempDir"])
                && wrapped.Ignored.Any(x => x.Contains("ProjectRoot"))  // 已不是配置项 → 当未知字段忽略
                && wrapped.Ignored.Any(x => x.Contains("NoSuchField"))
                && wrapped.Ignored.Any(x => x.Contains("MaxContextTokens"));
            Console.WriteLine($"  包裹与非法字段: {okWrapped} → {(okWrapped ? "OK" : "FAIL")}");

            // ③ 数组整体替换；坏 JSON / 顶层非对象只影响该层，不抛异常
            var arraySettings = new AgentSettings { AllowedTools = ["read_file", "grep"] };
            SettingsLayers.ApplyJson(arraySettings, "/w/.claude/settings.json",
                """{"AllowedTools":["write_file"]}""");
            var broken = SettingsLayers.ApplyJson(new AgentSettings(), "/w/.claude/settings.json", "{ not json");
            var notObject = SettingsLayers.ApplyJson(new AgentSettings(), "/w/.claude/settings.json", "[1,2]");
            var okArray = arraySettings.AllowedTools.SequenceEqual(["write_file"])
                && broken.Error is not null && broken.Applied.Count == 0
                && notObject.Error is not null;
            Console.WriteLine($"  数组替换与坏文件: {okArray} → {(okArray ? "OK" : "FAIL")}");

            // ③b 枚举字符串：settings.json 里 McpServers 的 Transport 写的是 "stdio" / "http"
            //     （appsettings 与 mcp.json 两处都是这个写法）。没有 JsonStringEnumConverter 时
            //     只有数字能反序列化，整个 McpServers 字段解析失败 → 被当成「类型与当前配置不符」
            //     静默跳过：用户改的 MCP 配置一条都不生效，提示还像是他自己写错了。
            var enumSettings = new AgentSettings();
            var enumLayer = SettingsLayers.ApplyJson(enumSettings, "/w/.skagent/settings.json",
                """{"McpServers":[{"Name":"rea","Transport":"stdio","Command":"node","Arguments":["x.mjs","mcp"]}]}""");
            var okEnumString = enumLayer.Applied.Contains("McpServers")
                && enumSettings.McpServers.Count == 1
                && enumSettings.McpServers[0].Transport == McpTransportType.Stdio
                && enumSettings.McpServers[0].Command == "node"
                && enumSettings.McpServers[0].Arguments!.SequenceEqual(["x.mjs", "mcp"]);
            Console.WriteLine($"  枚举按名字读（Transport: stdio）: {(okEnumString ? "OK" : "FAIL")}");

            // ④ ApplyAll 顺序：项目 → 本地（后者优先）；缺文件不算错误；坏文件不阻断上一层
            var layerRoot = Path.Combine(Path.GetTempPath(), "skagent-layers-" + Guid.NewGuid().ToString("N")[..8]);
            var claudeDir = Path.Combine(layerRoot, ".claude");
            Directory.CreateDirectory(claudeDir);
            try
            {
                File.WriteAllText(Path.Combine(claudeDir, "settings.json"),
                    """{"Model":"project-model","ReadOnlyMode":true,"MaxContextTokens":1234}""");
                File.WriteAllText(Path.Combine(claudeDir, "settings.local.json"),
                    """{"Model":"local-model"}""");

                var ordered = new AgentSettings { Model = "base-model" };
                var results = SettingsLayers.ApplyAll(ordered, layerRoot);
                var okOrder = results.Count == 2
                    && results[0].Path.EndsWith("settings.json") && results[0].Applied.Contains("Model")
                    && results[1].Path.EndsWith("settings.local.json") && results[1].Applied.Contains("Model")
                    && ordered.Model == "local-model"        // 本地层最后应用 → 优先
                    && ordered.ReadOnlyMode
                    && ordered.MaxContextTokens == 1234;
                Console.WriteLine($"  项目→本地优先级: {okOrder} → {(okOrder ? "OK" : "FAIL")}");

                // 坏文件：本地层损坏时上一层的值仍生效，且错误被记录（启动不失败）
                File.WriteAllText(Path.Combine(claudeDir, "settings.local.json"), "{ broken");
                var degraded = new AgentSettings { Model = "base-model" };
                var degradedResults = SettingsLayers.ApplyAll(degraded, layerRoot);
                var okDegraded = degraded.Model == "project-model"
                    && degradedResults[1].Error is not null
                    && degradedResults[1].Applied.Count == 0;
                Console.WriteLine($"  坏层退化: {okDegraded} → {(okDegraded ? "OK" : "FAIL")}");

                // 缺文件：Exists=false 且无错误；摘要文案区分「有层 / 无层」
                File.Delete(Path.Combine(claudeDir, "settings.local.json"));
                var missing = SettingsLayers.ApplyFile(new AgentSettings(), Path.Combine(claudeDir, "settings.local.json"));
                var summaryWith = SettingsLayers.DescribeSummary(SettingsLayers.ApplyAll(new AgentSettings(), layerRoot), layerRoot);
                var summaryEmpty = SettingsLayers.DescribeSummary([], layerRoot);
                var okMissing = !missing.Exists && missing.Error is null
                    && summaryWith.Contains("settings.json 覆盖 3 项")
                    && summaryEmpty.StartsWith("无（未发现");
                Console.WriteLine($"  缺文件与摘要: {okMissing} → {(okMissing ? "OK" : "FAIL")}");

                // .skagent 优先、.claude 仅兼容读：我们自己不再往 .claude 里写东西。
                var skagentDir = Path.Combine(layerRoot, ".skagent");
                Directory.CreateDirectory(skagentDir);
                File.WriteAllText(Path.Combine(skagentDir, "settings.json"), """{"Model":"skagent-model"}""");
                var prefer = new AgentSettings { Model = "base-model" };
                var preferResults = SettingsLayers.ApplyAll(prefer, layerRoot);
                var okSkagentPreferred = prefer.Model == "skagent-model"
                    && preferResults[0].Path.Replace('\\', '/').EndsWith(".skagent/settings.json")
                    && SettingsLayers.ProjectSettingsPath(layerRoot).Replace('\\', '/').EndsWith(".skagent/settings.json");
                Console.WriteLine($"  .skagent 优先（.claude 兼容读）: {(okSkagentPreferred ? "OK" : "FAIL")}");

                var okLayers = okOverride && okWrapped && okArray && okEnumString && okOrder && okDegraded && okMissing
                    && okSkagentPreferred;
                Console.WriteLine($"  【测试 3.43】{(okLayers ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(layerRoot, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.44 记忆分层（CLAUDE.md / .claude / CLAUDE.local.md / ~/.claude）+ /memory
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.44】记忆分层与 /memory");

            var memBase = Path.Combine(Path.GetTempPath(), "skagent-mem-" + Guid.NewGuid().ToString("N")[..8]);
            var memProj = Path.Combine(memBase, "proj");
            var userMem = Path.Combine(memBase, "user", ".claude", "CLAUDE.md");
            Directory.CreateDirectory(Path.Combine(memProj, ".claude"));
            Directory.CreateDirectory(Path.GetDirectoryName(userMem)!);
            try
            {
                File.WriteAllText(Path.Combine(memProj, "CLAUDE.local.md"), "本机规则：不要提交本地路径");
                File.WriteAllText(Path.Combine(memProj, ".claude", "CLAUDE.md"), "项目级规则：统一用 edit_file");
                File.WriteAllText(Path.Combine(memProj, "CLAUDE.md"), "项目根规则：提交前构建");
                File.WriteAllText(Path.Combine(memProj, "AGENTS.md"), "AGENTS 规则：先读 CLAUDE.md");
                File.WriteAllText(Path.Combine(memBase, "CLAUDE.md"), "上级目录规则：编码用 UTF-8");
                File.WriteAllText(userMem, "用户级规则：回答用中文");

                // ① 枚举顺序与来源标注（本机私有 → 项目级 → 项目根 → 上级 → 用户级）
                var entries = MemoryStore.Enumerate(memProj, maxAncestors: 1, userMem);
                var kinds = entries.Select(e => e.Kind).ToArray();
                var okOrderMem = kinds.SequenceEqual(["local", "project", "root", "root", "upstream", "user"])
                    && entries[0].Label.Contains("本机私有")
                    && entries[1].Label.Contains("项目级")
                    && entries[^1].Label.Contains("用户级")
                    && entries[^2].Label.Contains("../CLAUDE.md");
                Console.WriteLine($"  分层顺序与来源: {okOrderMem} → {(okOrderMem ? "OK" : "FAIL")}");

                // ② 去重：用户级与项目文件指向同一路径时不重复
                var dedup = MemoryStore.Enumerate(memProj, maxAncestors: 0,
                    userMemoryPath: Path.Combine(memProj, "CLAUDE.md"));
                var okDedup = dedup.Count == 4 && dedup.All(e => e.Kind != "user");
                Console.WriteLine($"  同路径去重: {okDedup} → {(okDedup ? "OK" : "FAIL")}");

                // ③ 注入：带用户级时包含其正文并标注；不传用户级参数时保持旧行为
                var (memText, memSummary, memStamp) = AgentService.ReadProjectConventions(memProj, 8000, 1, userMem);
                var (noUserText, _, _) = AgentService.ReadProjectConventions(memProj, 8000, 1);
                var okInject = memText.Contains("用户级规则：回答用中文")
                    && memText.Contains("用户级")
                    && memSummary.Contains("本机私有") && memSummary.Contains("用户级")
                    && memStamp.Contains("user")           // 指纹包含全部来源路径
                    && !noUserText.Contains("用户级规则")
                    && memText.IndexOf("本机规则", StringComparison.Ordinal)
                        < memText.IndexOf("用户级规则", StringComparison.Ordinal);
                Console.WriteLine($"  注入与优先级: {okInject} → {(okInject ? "OK" : "FAIL")}");

                // ④ /memory 参数解析
                var pList = MemoryStore.ParseCommand("");
                var pShow = MemoryStore.ParseCommand("local");
                var pAdd = MemoryStore.ParseCommand("add project 提交前先跑 dotnet build");
                var pAddMulti = MemoryStore.ParseCommand("add user 第一条 第二条");
                var pAddNoContent = MemoryStore.ParseCommand("add local");
                var pEditNoTarget = MemoryStore.ParseCommand("edit");
                var okParseMem = pList.Action == "list"
                    && pShow == ("show", "local", "")
                    && pAdd == ("add", "project", "提交前先跑 dotnet build")
                    && pAddMulti.Content == "第一条 第二条"
                    && pAddNoContent.Action == "error"
                    && pEditNoTarget.Action == "error"
                    && MemoryStore.ParseCommand("bogus").Action == "show";
                Console.WriteLine($"  /memory 参数解析: {okParseMem} → {(okParseMem ? "OK" : "FAIL")}");

                // ⑤ 目标解析：短名 → 路径（大小写不敏感），未知为 null
                var resolvedLocal = MemoryStore.ResolveTarget(memProj, "LOCAL", userMem);
                var resolvedUser = MemoryStore.ResolveTarget(memProj, "user", userMem);
                var okResolveMem = resolvedLocal is not null && resolvedLocal.EndsWith("CLAUDE.local.md")
                    && resolvedUser == userMem
                    && MemoryStore.ResolveTarget(memProj, "nope", userMem) is null
                    && MemoryStore.Targets(memProj, userMem).Select(t => t.Name).SequenceEqual(["local", "project", "root", "user"]);
                Console.WriteLine($"  目标解析: {okResolveMem} → {(okResolveMem ? "OK" : "FAIL")}");

                // ⑥ 追加：自动建目录/标题、多行逐条、重复追加不加标题、空内容拒绝
                var addPath = Path.Combine(memBase, "new", "CLAUDE.local.md");
                var firstAdd = MemoryStore.AppendEntry(addPath, "第一条", "测试记忆");
                var firstText = File.ReadAllText(addPath);
                var secondAdd = MemoryStore.AppendEntry(addPath, "第二行\n第三行", "测试记忆");
                var secondText = File.ReadAllText(addPath);
                var emptyAdd = MemoryStore.AppendEntry(addPath, "  ", "测试记忆");
                var okAppend = firstAdd.Contains("已写入")
                    && firstText.StartsWith("# 测试记忆") && firstText.Contains("- 第一条")
                    && secondText.Split("# 测试记忆").Length == 2      // 不重复写标题
                    && secondText.Contains("- 第二行") && secondText.Contains("- 第三行")
                    && emptyAdd.Contains("内容为空");
                Console.WriteLine($"  追加写入: {okAppend} → {(okAppend ? "OK" : "FAIL")}");

                // ⑦ /remember 参数解析：默认落项目根，--目标 前缀切到对应层，未知前缀当正文
                var rEmpty = MemoryStore.ParseRememberCommand("");
                var rPlain = MemoryStore.ParseRememberCommand("  提交前先跑 dotnet build  ");
                var rUser = MemoryStore.ParseRememberCommand("--user 统一用 UTF-8");
                var rRoot = MemoryStore.ParseRememberCommand("--root 回答用中文");
                var rNoContent = MemoryStore.ParseRememberCommand("--project");
                var rBogus = MemoryStore.ParseRememberCommand("--bogus 一句话");
                var okParseRemember = rEmpty == ("", "")
                    && rPlain == ("root", "提交前先跑 dotnet build")
                    && rUser == ("user", "统一用 UTF-8")
                    && rRoot == ("root", "回答用中文")
                    && rNoContent == ("project", "")
                    && rBogus == ("root", "--bogus 一句话")
                    && MemoryStore.DefaultRememberTarget == "root";
                Console.WriteLine($"  /remember 参数解析: {okParseRemember} → {(okParseRemember ? "OK" : "FAIL")}");

                // ⑧ 命令候选（/mem 同时命中 /memory 与 /remember）
                var okMemCmd = InputBuffer.MatchCommands("/mem").Any(c => c.Command == "/memory");
                var okRememberCmd = InputBuffer.MatchCommands("/rem").Any(c => c.Command == "/remember")
                    && InputBuffer.MatchCommands("/remem").Count == 1;   // 只命中 /remember，不误带 /memory
                Console.WriteLine($"  命令候选: {okMemCmd && okRememberCmd} → {((okMemCmd && okRememberCmd) ? "OK" : "FAIL")}");

                var okMemory = okOrderMem && okDedup && okInject && okParseMem && okResolveMem && okAppend
                    && okParseRemember && okMemCmd && okRememberCmd;
                Console.WriteLine($"  【测试 3.44】{(okMemory ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(memBase, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.45 生命周期钩子（8 事件 + 阻断/观察语义 + 环境变量）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.45】生命周期钩子（阻断 / 观察）");

            var lifeRoot = Path.Combine(Path.GetTempPath(), "skagent-lifehook-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(lifeRoot);
            var isWinHook = OperatingSystem.IsWindows();
            // Windows：cmd 的 echo 按控制台 OEM 代码页输出（英文 runner 上是 437，中文会被打成 `?`），
            // 换 `chcp 65001` 也救不了内建 echo；改用 PowerShell 以 UTF-8 原样写出，与代码页无关。
            const string psEchoPrefix = "powershell -NoProfile -NonInteractive -Command \"[Console]::OutputEncoding=[Text.Encoding]::UTF8; [Console]::Out.Write(";
            var echoEventPrompt = isWinHook
                ? psEchoPrefix + "$env:AGENT_EVENT + ':' + $env:AGENT_PROMPT)\""
                : "echo \"$AGENT_EVENT:$AGENT_PROMPT\"";
            var echoEventReply = isWinHook
                ? psEchoPrefix + "$env:AGENT_EVENT + ':' + $env:AGENT_REPLY)\""
                : "echo \"$AGENT_EVENT:$AGENT_REPLY\"";
            var blockCmd = isWinHook ? "echo nope & exit /b 3" : "echo nope; exit 3";
            var warnCmd = isWinHook ? "echo warn & exit /b 2" : "echo warn; exit 2";

            // ① 8 个事件的定义与归一化（大小写不敏感 + pre/post 简写 + 未知为空）
            var expectedEvents = new[]
            {
                "preToolUse", "postToolUse", "userPromptSubmit", "sessionStart",
                "sessionEnd", "preCompact", "stop", "subagentStop",
            };
            var okEventList = ToolHookRunner.Events.SequenceEqual(expectedEvents);
            var okNormalize = ToolHookRunner.NormalizeEvent("PRE") == "preToolUse"
                && ToolHookRunner.NormalizeEvent(" post ") == "postToolUse"
                && ToolHookRunner.NormalizeEvent("USERPROMPTSUBMIT") == "userPromptSubmit"
                && ToolHookRunner.NormalizeEvent("sessionstart") == "sessionStart"
                && ToolHookRunner.NormalizeEvent("SessionEnd") == "sessionEnd"
                && ToolHookRunner.NormalizeEvent("precompact") == "preCompact"
                && ToolHookRunner.NormalizeEvent("STOP") == "stop"
                && ToolHookRunner.NormalizeEvent("subagentStop") == "subagentStop"
                && ToolHookRunner.NormalizeEvent("") == ""
                && ToolHookRunner.NormalizeEvent("during") == "";

            // ② HookStore 接受新事件；/hooks add 的用法提示也指向新事件
            var storeSession = HookStore.TryCreate("sessionStart", "*", "echo hi", 5);
            var storeSub = HookStore.TryCreate("subagentstop", "review", "echo hi");
            var addLife = HookStore.ParseAdd("sessionStart * echo hi");
            var addBadLife = HookStore.ParseAdd("during x cmd");
            var okStoreLife = storeSession is { Event: "sessionStart", Matcher: ".*", TimeoutSeconds: 5 }
                && storeSub is { Event: "subagentStop", Matcher: "review" }
                && addLife.Rule is { Event: "sessionStart" }
                && addBadLife.Rule is null && addBadLife.Error!.Contains("userPromptSubmit");

            // ③ 可阻断事件：通过时带上钩子输出；非零退出时 Allowed=false 且原因注明事件名
            var blockingRunner = new ToolHookRunner(new[]
            {
                new ToolHookConfig { Event = "userPromptSubmit", Matcher = ".*", Command = echoEventPrompt },
                new ToolHookConfig { Event = "preCompact", Matcher = ".*", Command = blockCmd },
            }, lifeRoot);
            var okPromptHook = await blockingRunner.RunBlockingAsync(
                ToolHookRunner.UserPromptSubmit, "",
                new Dictionary<string, string> { ["AGENT_PROMPT"] = "把模板生成出来" }, CancellationToken.None);
            var compactHook = await blockingRunner.RunBlockingAsync(
                ToolHookRunner.PreCompact, "",
                new Dictionary<string, string> { ["AGENT_REASON"] = "auto" }, CancellationToken.None);
            var okBlocking = okPromptHook is { Allowed: true }
                && okPromptHook.Message.Trim() == "userPromptSubmit:把模板生成出来"
                && !compactHook.Allowed && compactHook.Message.Contains("nope") && compactHook.Message.Contains("preCompact");

            // ④ 只观察事件：非零退出不阻断，只追加退出码；未命中不执行命令
            var observingRunner = new ToolHookRunner(new[]
            {
                new ToolHookConfig { Event = "stop", Matcher = ".*", Command = echoEventReply },
                new ToolHookConfig { Event = "sessionEnd", Matcher = ".*", Command = warnCmd },
            }, lifeRoot);
            var stopOut = await observingRunner.RunObservingAsync(
                ToolHookRunner.Stop, "",
                new Dictionary<string, string> { ["AGENT_REPLY"] = "已完成" }, CancellationToken.None);
            var endOut = await observingRunner.RunObservingAsync(ToolHookRunner.SessionEnd, "",
                new Dictionary<string, string>(), CancellationToken.None);
            var okObserving = stopOut.Trim() == "stop:已完成"
                && endOut.Contains("warn") && endOut.Contains("退出码 2") && endOut.Contains("sessionEnd");

            // ⑤ 统计/命中查询：HasEvent、EventCounts、DescribeCounts、subagentStop 按代理名匹配
            var counts = observingRunner.EventCounts();
            var okCounts = observingRunner.HasEvent("stop")
                && !observingRunner.HasEvent("preCompact")
                && counts["stop"] == 1 && counts["preCompact"] == 0
                && observingRunner.DescribeCounts().Contains("stop 1 条")
                && !observingRunner.DescribeCounts().Contains("preToolUse");

            var subRunner = new ToolHookRunner(new[]
            {
                new ToolHookConfig { Event = "subagentStop", Matcher = "^review", Command = "echo done" },
            }, lifeRoot);
            var okSubMatch = subRunner.Matches("subagentStop", "reviewer")
                && !subRunner.Matches("subagentStop", "coder")
                && subRunner.DescribeCounts() == "subagentStop 1 条";

            Console.WriteLine($"  事件定义与归一化: {(okEventList && okNormalize ? "OK" : "FAIL")}");
            Console.WriteLine($"  存储层接受新事件: {(okStoreLife ? "OK" : "FAIL")}");
            Console.WriteLine($"  阻断语义/env 传参: {(okBlocking ? "OK" : "FAIL")}");
            Console.WriteLine($"  观察语义/退出码: {(okObserving ? "OK" : "FAIL")}");
            Console.WriteLine($"  统计与主体匹配: {(okCounts && okSubMatch ? "OK" : "FAIL")}");

            try { Directory.Delete(lifeRoot, recursive: true); } catch { }
            var okLife = okEventList && okNormalize && okStoreLife && okBlocking && okObserving && okCounts && okSubMatch;
            Console.WriteLine($"  【测试 3.45】{(okLife ? "全部 OK" : "存在失败项")}\n");
        }
    }
}
