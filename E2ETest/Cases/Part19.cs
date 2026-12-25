using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using SKAgent.Core;
using SKAgent.Llm;
using SKAgent.Plugins;

// -----------------------------------------------------------------
// 离线用例：测试 3.362 – 3.369。来自会话 20261211-110721（PC/App 商城）与 20261207-143528（MasterGo 取图）：
//   3.362 Vite / Rollup 的失败锚点与调用栈过滤（失败原因只有一行，旧锚点一条都认不出）；
//   3.363 run_tests 汇总算出失败数、却定位不到失败名时仍要带诊断；
//   3.364 view_image 回执带文件大小与修改时间（重截的截图不再被判成「重复调用」）；
//   3.365 FailureHint 新增 Playwright 浏览器缺失 / adb 版本不一致 / YAML 重复键三条规则；
//   3.366 MCP 部分成功（正文有「保存失败」+ visibility=hidden）追加诊断，协议层错误不追加；
//   3.367 MCP 长调用的动态计时：ToolFunction.Quiet、进度数值/消息格式化、调用行文案、进度通道门控；
//   3.368 会话文件头写 cwd + 系统提示「用户点名的目录就是落地位置」；
//   3.369 repo_overview 首行给绝对路径并列出空目录（用户点名的 UI/、App/ 当时都是空的）。
// -----------------------------------------------------------------
partial class Program
{
    static void Part19(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        _ = cmdArgs; _ = onlyChat; _ = root; _ = skillsDir;
        if (!onlyPlugin && onlyChat) return;   // 只有对话模式时不跑

        TestViteFailureAnchor362();
        TestTestDiagnosticsGate363();
        TestViewImageReceipt364();
        TestFailureHintNewRules365();
        TestMcpPartialSave366();
        TestMcpQuietProgress367();
        TestSessionCwdAndNamedDirs368();
        TestRepoOverviewEmptyDirs369();
    }

    // -----------------------------------------------------------------
    // 3.362 Vite / Rollup 失败锚点与调用栈过滤
    // -----------------------------------------------------------------
    static void TestViteFailureAnchor362()
    {
        Console.WriteLine("【测试 3.362】Vite/Rollup 失败原因：锚点识别 + 锚点块/兜底都滤掉调用栈");

        // ① 栈帧判定：只认「at + 行号/括号/in 文件」的形态，普通英文句子不误判
        var okFrame = BuildPlugin.IsStackFrame("at transform (/a/b.js:1:2)")
            && BuildPlugin.IsStackFrame("at Foo.Bar() in C:\\x.cs:line 12")
            && BuildPlugin.IsStackFrame("at handleError (file:///a/b.js)")
            && !BuildPlugin.IsStackFrame("at least 3 items")
            && !BuildPlugin.IsStackFrame("at end");
        Console.WriteLine($"  栈帧形态判定: {(okFrame ? "OK" : "FAIL")}");

        // ② 四种 Vite 失败形态都要被当成锚点（旧实现只看 Target failed / BUILD FAILED 这类）
        var viteCases = new[]
        {
            "error during build:",
            "x Build failed in 1.20s",
            "Could not resolve \"./components/Header.vue\" from \"src/App.vue\"",
            "Failed to resolve import \"vue\" from \"src/main.js\"",
        };
        var okAnchors = AllAreAnchors(viteCases);
        static bool AllAreAnchors(string[] cases)
        {
            foreach (var line in cases)
                if (!BuildPlugin.LooksLikeBuildFailure(line))
                    return false;
            return true;
        }
        Console.WriteLine($"  四种失败锚点: {(okAnchors ? "OK" : "FAIL")}");

        // ③ 锚点块：原因行之后遇到栈帧就停，栈帧不占预算、不顶掉原因
        var vite = new StringBuilder()
            .AppendLine("vite v5.4.0 building for production...")
            .AppendLine("transforming...")
            .AppendLine("x Build failed in 1.20s")
            .AppendLine("error during build:")
            .AppendLine("Could not resolve \"./components/Header.vue\" from \"src/App.vue\"")
            .AppendLine("    at resolve (node_modules/vite/dist/node/chunks/dep.js:4863:23)")
            .AppendLine("    at async ModuleLoader.resolveId (node_modules/vite/dist/node/chunks/dep.js:4900:9)")
            .ToString();
        var section = BuildPlugin.ExtractErrorSection(vite);
        var okBlock = section.Contains("error during build", StringComparison.Ordinal)
            && section.Contains("Could not resolve \"./components/Header.vue\"", StringComparison.Ordinal)
            && !section.Contains("at resolve", StringComparison.Ordinal)
            && !section.Contains("at async ModuleLoader", StringComparison.Ordinal);
        Console.WriteLine($"  锚点块在栈帧处截断: {(okBlock ? "OK" : "FAIL")}");

        // ④ 兜底：没有锚点时按「含 error」取行，但栈帧里的 error 字样不算
        var onlyFrames = new StringBuilder()
            .AppendLine("Unhandled error in anonymous module")
            .AppendLine("    at handleError (/bundle.js:1:2)")
            .AppendLine("    at apply (/bundle.js:5:6)")
            .ToString();
        var fallback = BuildPlugin.ExtractErrorSection(onlyFrames);
        var okFallback = fallback.Contains("Unhandled error in anonymous module", StringComparison.Ordinal)
            && !fallback.Contains("at handleError", StringComparison.Ordinal)
            && !fallback.Contains("at apply", StringComparison.Ordinal);
        Console.WriteLine($"  兜底滤掉栈帧: {(okFallback ? "OK" : "FAIL")}");

        var ok362 = okFrame && okAnchors && okBlock && okFallback;
        Console.WriteLine($"  【测试 3.362】{(ok362 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.363 run_tests：失败名定位不到时仍给诊断
    // -----------------------------------------------------------------
    static void TestTestDiagnosticsGate363()
    {
        Console.WriteLine("【测试 3.363】run_tests 失败但失败名定位不到时仍追加诊断");

        // 会话 20261211 类场景：Flutter 进度行算出 +3 -2，但失败名全是空/加载中，
        // 旧实现只回「通过 3 / 失败 2」，模型既不知道哪两个失败、也不知道为什么失败。
        var unlocatable = new BuildPlugin.TestSummary(3, 2, 0, 5, []);
        var located = new BuildPlugin.TestSummary(3, 2, 0, 5, ["a_test.dart: foo", "b_test.dart: bar"]);

        var okGate = BuildPlugin.NeedsTestDiagnostics(1, null)
            && BuildPlugin.NeedsTestDiagnostics(1, new BuildPlugin.TestSummary(0, 0, 0, 0, []))
            && BuildPlugin.NeedsTestDiagnostics(1, unlocatable)
            && !BuildPlugin.NeedsTestDiagnostics(1, located)
            && !BuildPlugin.NeedsTestDiagnostics(0, unlocatable)
            && !BuildPlugin.NeedsTestDiagnostics(0, null);
        Console.WriteLine($"  诊断追加的四种形态: {(okGate ? "OK" : "FAIL")}");

        // 纯函数口径与「真失败一定给上下文」一致：汇总算得出 3/2，但输出里没有一条
        // `Failed …` 用例行（dotnet / Flutter 都可能只给计数），失败名列表为空 → 要带诊断。
        var noNames = new StringBuilder()
            .AppendLine("Failed!  - Failed:     2, Passed:     3, Skipped:     0, Total:     5, Duration: 1 s")
            .AppendLine("xunit.runner.visualstudio 已跳过收集（示例）")
            .ToString();
        var summary = BuildPlugin.ParseTestSummary(noNames);
        var okParsed = summary is { Passed: 3, Failed: 2 }
            && summary.Failures.Count == 0
            && BuildPlugin.NeedsTestDiagnostics(1, summary);
        Console.WriteLine($"  解析结果与诊断判定同口径: {(okParsed ? "OK" : "FAIL")}");

        var ok363 = okGate && okParsed;
        Console.WriteLine($"  【测试 3.363】{(ok363 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.364 view_image 回执带文件大小与修改时间
    // -----------------------------------------------------------------
    static void TestViewImageReceipt364()
    {
        Console.WriteLine("【测试 3.364】view_image 回执带大小与修改时间，重截的截图不再逐字相同");

        var dir364 = Path.Combine(Path.GetTempPath(), "skagent-e2e-364-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir364);
        try
        {
            static byte[] Png364() =>
            [
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
                0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89,
            ];

            var shot = Path.Combine(dir364, "shot.png");
            File.WriteAllBytes(shot, Png364());
            var fs364 = new FileSystemPlugin(dir364, approveChanges: false, pathAccess: PathAccessMode.Deny);
            var img364 = new ImagePlugin(fs364);
            ImagePlugin.DiscardPending();

            // ① 回执带「文件信息：」与大小/时间；原有「已附上 N 张」「不要写 OCR」不回归
            var first = img364.ViewImage("shot.png");
            var okInfo = first.Contains("已附上 1 张图片", StringComparison.Ordinal)
                && first.Contains("文件信息：shot.png", StringComparison.Ordinal)
                && first.Contains("，修改于 ", StringComparison.Ordinal)
                && first.Contains("KB", StringComparison.Ordinal)
                && first.Contains("不要写 OCR", StringComparison.Ordinal);
            ImagePlugin.TakePending();
            Console.WriteLine($"  回执带大小与修改时间: {(okInfo ? "OK" : "FAIL")}");

            // ② 同一路径重新导出（字节相同、时间戳变了）→ 回执不再逐字相同，
            //    ToolRepeatGuard 的「同参数同结果」就不会把重截当成重复调用。
            File.SetLastWriteTime(shot, new DateTime(2020, 1, 2, 3, 4, 5));
            var second = img364.ViewImage("shot.png");
            ImagePlugin.TakePending();
            var okDiff = first != second
                && second.Contains("2020-01-02 03:04:05", StringComparison.Ordinal);
            Console.WriteLine($"  重导出后回执随之变化: {(okDiff ? "OK" : "FAIL")}");

            var ok364 = okInfo && okDiff;
            Console.WriteLine($"  【测试 3.364】{(ok364 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            ImagePlugin.DiscardPending();
            try { Directory.Delete(dir364, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.365 FailureHint：Playwright / adb / YAML 三条新规则
    // -----------------------------------------------------------------
    static void TestFailureHintNewRules365()
    {
        Console.WriteLine("【测试 3.365】FailureHint 新增 Playwright / adb / YAML 三条规则");

        // ① Playwright：包在、浏览器二进制没下载。两条特征同现才认；普通路径错误不误判
        var pwMissing = "Error: browserType.launch: Executable doesn't exist at "
            + @"C:\Users\u\AppData\Local\ms-playwright\chromium-1148\chrome-win\chrome.exe";
        var okPw = FailureHint.IsPlaywrightBrowserMissing(pwMissing)
            && !FailureHint.IsPlaywrightBrowserMissing("Executable doesn't exist at C:\\foo.exe")
            && !FailureHint.IsPlaywrightBrowserMissing("playwright: page crashed")
            && (FailureHint.For(pwMissing) ?? "").Contains("npx playwright install chromium", StringComparison.Ordinal)
            && (FailureHint.For(pwMissing) ?? "").Contains("msedge", StringComparison.Ordinal);
        Console.WriteLine($"  Playwright 浏览器缺失: {(okPw ? "OK" : "FAIL")}");

        // ② adb：客户端/服务端版本不一致，给「统一到同一份 adb」而不是反复 devices
        var adb = "adb server version (41) doesn't match this client (39); killing...";
        var adbHint = FailureHint.For(adb) ?? "";
        var okAdb = adbHint.Contains("where adb", StringComparison.Ordinal)
            && adbHint.Contains("kill-server", StringComparison.Ordinal)
            && adbHint.Contains("不要反复 `adb devices`", StringComparison.Ordinal)
            && FailureHint.For("adb server version (41) does not match this client (39)") is not null
            && FailureHint.For("error: no devices/emulators found") is null;
        Console.WriteLine($"  adb 版本不一致: {(okAdb ? "OK" : "FAIL")}");

        // ③ YAML 重复键：报错带 traceback，但根因是重复键，不能被「Python 运行期异常」盖掉
        var yaml = new StringBuilder()
            .AppendLine("Traceback (most recent call last):")
            .AppendLine("  File \"build.py\", line 12, in <module>")
            .AppendLine("    cfg = yaml.safe_load(text)")
            .AppendLine("ruamel.yaml.constructor.DuplicateKeyError: while constructing a mapping")
            .AppendLine("  in \"config.yaml\", line 7, column 3")
            .AppendLine("found duplicate key \"theme\" with value \"dark\"")
            .ToString();
        var yamlHint = FailureHint.For(yaml) ?? "";
        var okYaml = FailureHint.IsYamlDuplicateKey(yaml)
            && !FailureHint.IsYamlDuplicateKey("duplicate key in database index")
            && yamlHint.Contains("同一层级", StringComparison.Ordinal)
            && yamlHint.Contains("合并", StringComparison.Ordinal)
            && !yamlHint.Contains("运行期异常", StringComparison.Ordinal);
        Console.WriteLine($"  YAML 重复键优先于 traceback 通用规则: {(okYaml ? "OK" : "FAIL")}");

        var ok365 = okPw && okAdb && okYaml;
        Console.WriteLine($"  【测试 3.365】{(ok365 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.366 MCP 部分成功诊断
    // -----------------------------------------------------------------
    static void TestMcpPartialSave366()
    {
        Console.WriteLine("【测试 3.366】MCP 部分成功：正文含「保存失败」+ visibility=hidden 时追加诊断");

        // 会话 20261211-110721 的原样形态：✅ 成功 2/12 张，其余十行「保存失败 … visibility=hidden」
        var partialText = new StringBuilder()
            .AppendLine("✅ 成功获取并保存预览图（成功 2/12 张）")
            .AppendLine("保存失败: 导出节点图片超时: 28:1192 (dispatchVisibility=hidden, visibility=hidden)")
            .AppendLine("保存失败: 导出节点图片超时: 28:1193 (dispatchVisibility=hidden, visibility=hidden)")
            .ToString();

        // ① 谓词：两条特征同现才算；只有一条都不算
        var okPredicate = McpPlugin.HasPartialSaveFailure(partialText)
            && !McpPlugin.HasPartialSaveFailure("保存失败: 磁盘已满")
            && !McpPlugin.HasPartialSaveFailure("dispatchVisibility=hidden")
            && !McpPlugin.HasPartialSaveFailure(null);
        Console.WriteLine($"  部分失败谓词: {(okPredicate ? "OK" : "FAIL")}");

        // ② IsError=false：正文保留、不添失败前缀，末尾追加可操作建议
        var okResult = McpPlugin.FormatToolResult(new CallToolResult
        {
            Content = [new TextContentBlock { Text = partialText }],
        });
        var okSuccess = okResult.StartsWith("✅ 成功获取并保存预览图", StringComparison.Ordinal)
            && !okResult.StartsWith("工具执行失败", StringComparison.Ordinal)
            && okResult.Contains("分批导出", StringComparison.Ordinal)
            && okResult.EndsWith(McpPlugin.PartialSaveAdvice, StringComparison.Ordinal);
        Console.WriteLine($"  协议成功但部分失败时追加建议: {(okSuccess ? "OK" : "FAIL")}");

        // ③ IsError=true：按失败处理（首行前缀），不再追加「部分成功」建议——失败建议另有通道
        var errorResult = McpPlugin.FormatToolResult(new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = partialText }],
        });
        var okError = errorResult.StartsWith("工具执行失败: ", StringComparison.Ordinal)
            && !errorResult.Contains(McpPlugin.PartialSaveAdvice, StringComparison.Ordinal);
        Console.WriteLine($"  协议失败不追加部分成功建议: {(okError ? "OK" : "FAIL")}");

        // ④ 正常成功结果逐字不变（不误伤没有部分失败的工具）
        var plain = McpPlugin.FormatToolResult(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "图层已保存" }],
        });
        var okPlain = plain == "图层已保存";
        Console.WriteLine($"  普通成功结果不受影响: {(okPlain ? "OK" : "FAIL")}");

        var ok366 = okPredicate && okSuccess && okError && okPlain;
        Console.WriteLine($"  【测试 3.366】{(ok366 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.367 MCP 长调用：安静标记、进度行、调用行文案
    // -----------------------------------------------------------------
    static void TestMcpQuietProgress367()
    {
        Console.WriteLine("【测试 3.367】MCP 长调用的动态计时：Quiet 标记 / 进度行 / 调用行文案");

        // ① 运行时包装的工具可以声明 Quiet（MCP 没有编译期契约表条目）；
        //    动态计时行（LiveElapsed）只看这一个标记，没有它就「看起来像死了」。
        var quietFn = ToolFunction.Create("get_screenshot", "截图",
            (_, _) => new ValueTask<object?>((object?)"ok"), quiet: true);
        var loudFn = ToolFunction.Create("plain_tool", "普通",
            (_, _) => new ValueTask<object?>((object?)"ok"));
        var plugin = new ToolPlugin("mastergo", "外部 MCP 服务器", [quietFn, loudFn]);
        var okQuiet = quietFn.Quiet
            && !loudFn.Quiet
            && plugin.TryGetFunction("get_screenshot", out var bound)
            && bound.Quiet
            && bound.PluginName == "mastergo"
            && new ToolRegistry([plugin]).TryGetFunction("mastergo", "plain_tool", out var plain)
            && !plain.Quiet;
        Console.WriteLine($"  Quiet 标记经 WithPlugin / 工具表保留: {(okQuiet ? "OK" : "FAIL")}");

        // ② 进度行：服务器给消息就用消息（剥 ANSI / 控制字符）；不给消息退回计数或百分比
        // 消息里的省略号是 East Asian Ambiguous 宽度、会撑破 \r 刷新行，Clean 会把它丢掉——
        // 进度行只是装饰，少一个 `…` 不损失信息。断言按清理后的形态写。
        var okProgress = McpPlugin.FormatProgress(new ProgressNotificationValue
            {
                Progress = 3, Total = 10, Message = "正在读取图层",
            }) == "正在读取图层"
            && McpPlugin.FormatProgress(new ProgressNotificationValue
            {
                Progress = 3, Total = 10, Message = "\u001b[31m正在读取图层\u001b[0m",
            }) == "正在读取图层"
            && McpPlugin.FormatProgress(new ProgressNotificationValue { Progress = 3, Total = 10 }) == "已处理 3/10"
            && McpPlugin.FormatProgress(new ProgressNotificationValue { Progress = 45, Total = 100 }) == "45%"
            && McpPlugin.FormatProgress(new ProgressNotificationValue { Progress = 3 }) == "已处理 3"
            && McpPlugin.FormatProgress(new ProgressNotificationValue { Progress = 2.5f, Total = 7 }) == "已处理 2.5/7";
        Console.WriteLine($"  进度行消息/计数/百分比: {(okProgress ? "OK" : "FAIL")}");

        // ③ Progress<T> 是异步投递的：一次调用结束后仍可能有迟到回调。
        //    通道未激活时 Report 必须丢弃，否则上一条任务的进度会挂到下一次调用上。
        CommandProgress.End();
        CommandProgress.Report("后台残留");
        var ignored = CommandProgress.LastDetail is null;
        CommandProgress.Begin();
        CommandProgress.Report("正在读取图层…");
        var seen = CommandProgress.LastDetail == "正在读取图层…" && CommandProgress.IsActive;
        CommandProgress.End();
        var cleared = CommandProgress.LastDetail is null && !CommandProgress.IsActive;
        Console.WriteLine($"  进度通道门控: {(ignored && seen && cleared ? "OK" : "FAIL")}");

        // ④ 调用行：MCP 工具一律「调用 <插件> 的 <函数>」，不把第一个参数（projectDir）当目标
        var mcpCall = new FunctionCallContent("get_selection_node", "mastergo", null,
            new ToolArguments { ["projectDir"] = @"C:\work\demo" });
        var builtinCall = new FunctionCallContent("run_command", "CommandPlugin", null,
            new ToolArguments { ["command"] = "dir" });
        var okTarget = AgentService.FormatCallTarget(mcpCall) == "调用 mastergo 的 get_selection_node"
            && AgentService.FormatCallTarget(builtinCall).Contains("dir", StringComparison.Ordinal)
            && !AgentService.FormatCallTarget(builtinCall).Contains("调用 CommandPlugin", StringComparison.Ordinal);
        Console.WriteLine($"  调用行文案: {(okTarget ? "OK" : "FAIL")}");

        var ok367 = okQuiet && okProgress && ignored && seen && cleared && okTarget;
        Console.WriteLine($"  【测试 3.367】{(ok367 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.368 会话头 cwd + 「点名的目录就是落地位置」
    // -----------------------------------------------------------------
    static void TestSessionCwdAndNamedDirs368()
    {
        Console.WriteLine("【测试 3.368】会话文件头写 cwd；系统提示写明用户点名的目录就是落地位置");

        var temp368 = Path.Combine(Path.GetTempPath(), "skagent-e2e-368-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp368);
        try
        {
            // ① 提供 workingRoot：头部多出 cwd，且仍是首行、不进 LoadRawLines
            var rootA = Path.Combine(temp368, "a");
            var rootB = Path.Combine(temp368, "b");
            Directory.CreateDirectory(rootA);
            Directory.CreateDirectory(rootB);

            static List<string> Lines368(SessionStore store, string root)
                => File.ReadAllLines(Path.Combine(root, store.SessionId + ".jsonl"), Encoding.UTF8)
                    .Where(l => !string.IsNullOrWhiteSpace(l)).ToList();

            var store368 = new SessionStore(rootA, workingRoot: @"C:\work\proj");
            store368.AppendUser("第一句");
            var raw368 = Lines368(store368, rootA);
            var cwd368 = "";
            using (var doc = JsonDocument.Parse(raw368[0]))
            {
                var h = doc.RootElement;
                if (h.TryGetProperty("cwd", out var c) && c.ValueKind == JsonValueKind.String)
                    cwd368 = c.GetString() ?? "";
            }
            static string Role368(string rawLine)
            {
                using var doc = JsonDocument.Parse(rawLine);
                return doc.RootElement.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
                    ? r.GetString() ?? ""
                    : "";
            }
            var okCwd = raw368.Count == 3
                && cwd368 == @"C:\work\proj"
                && store368.LoadRawLines().All(l => Role368(l) != "header");
            Console.WriteLine($"  文件头写入 cwd: {(okCwd ? "OK" : "FAIL")}");

            // ② 不提供 workingRoot：旧形态不变（header 三个字段，不加 cwd）——离线 / 测试调用不受影响
            var storePlain = new SessionStore(rootB);
            storePlain.AppendUser("第一句");
            var rawPlain = Lines368(storePlain, rootB);
            var hasCwdPlain = false;
            using (var doc = JsonDocument.Parse(rawPlain[0]))
                hasCwdPlain = doc.RootElement.TryGetProperty("cwd", out _);
            var okPlain = rawPlain.Count == 3 && !hasCwdPlain;
            Console.WriteLine($"  未提供工作目录时不加字段: {(okPlain ? "OK" : "FAIL")}");

            // ③ 系统提示：用户点名的目录就是落地位置，空目录直接写，不要另起同类新目录
            var section = AgentService.BuildWorkingDirectorySection(@"C:\work\proj");
            var okSection = section.Contains("用户点名的目录", StringComparison.Ordinal)
                && section.Contains("**就是**落地位置", StringComparison.Ordinal)
                && section.Contains("不要另起一个意思相近的新目录", StringComparison.Ordinal)
                && section.Contains("空是正常情况", StringComparison.Ordinal)
                && section.Contains("repo_overview", StringComparison.Ordinal);
            Console.WriteLine($"  提示写明点名目录即落地位置: {(okSection ? "OK" : "FAIL")}");

            var ok368 = okCwd && okPlain && okSection;
            Console.WriteLine($"  【测试 3.368】{(ok368 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(temp368, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.369 repo_overview：绝对路径 + 空目录
    // -----------------------------------------------------------------
    static void TestRepoOverviewEmptyDirs369()
    {
        Console.WriteLine("【测试 3.369】repo_overview 首行给绝对路径，并列出用户点名的空目录");

        var dir369 = Path.Combine(Path.GetTempPath(), "skagent-e2e-369-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir369);
        try
        {
            // 会话 20261211-110721 的原样布局：根下只有一个 README，UI/ 与 App/ 是用户点名但当时为空
            Directory.CreateDirectory(Path.Combine(dir369, "UI"));
            Directory.CreateDirectory(Path.Combine(dir369, "App"));
            File.WriteAllText(Path.Combine(dir369, "README.md"), "# demo", new UTF8Encoding(false));

            var fs369 = new FileSystemPlugin(dir369, approveChanges: false, pathAccess: PathAccessMode.Deny);
            var ov = fs369.RepoOverview();

            // ① 第一行就是绝对路径（模型据此核对「我在哪」），相对标签在同一行
            var firstLine = ov.Split('\n')[0];
            var okAbs = firstLine.StartsWith("项目概览: " + dir369, StringComparison.Ordinal)
                && firstLine.Contains("（基础目录）", StringComparison.Ordinal);
            Console.WriteLine($"  首行为绝对路径: {(okAbs ? "OK" : "FAIL")}");

            // ② 空目录单独列一行，目录树里也标「(空目录)」；文件统计不把它们算成文件
            var okEmpty = ov.Contains("空目录: ", StringComparison.Ordinal)
                && ov.Contains("UI", StringComparison.Ordinal)
                && ov.Contains("App", StringComparison.Ordinal)
                && ov.Contains("(空目录)", StringComparison.Ordinal)
                && ov.Contains("文件: 1", StringComparison.Ordinal);
            Console.WriteLine($"  空目录显式列出: {(okEmpty ? "OK" : "FAIL")}");

            // ③ 子目录起点也带绝对路径（相对基础目录的标签保留）
            var sub = fs369.RepoOverview("UI");
            var okSub = sub.Split('\n')[0].StartsWith("项目概览: " + Path.Combine(dir369, "UI"), StringComparison.Ordinal)
                && sub.Contains("相对基础目录: UI", StringComparison.Ordinal);
            Console.WriteLine($"  子目录起点同样带绝对路径: {(okSub ? "OK" : "FAIL")}");

            // ④ 有文件的目录不算空目录（不能因为有个 .gitkeep 之类就漏掉，也不能反过来误报）
            File.WriteAllText(Path.Combine(dir369, "App", "app.csproj"), "<Project />", new UTF8Encoding(false));
            var ov2 = fs369.RepoOverview();
            var appLine = ov2.Split('\n').FirstOrDefault(l => l.StartsWith("空目录: ", StringComparison.Ordinal)) ?? "";
            var okNotStale = !appLine.Contains("App", StringComparison.Ordinal);
            Console.WriteLine($"  有文件后不再列出: {(okNotStale ? "OK" : "FAIL")}");

            var ok369 = okAbs && okEmpty && okSub && okNotStale;
            Console.WriteLine($"  【测试 3.369】{(ok369 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir369, recursive: true); } catch { }
        }
    }
}
