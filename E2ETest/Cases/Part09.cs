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

// 离线用例：测试 3.165 – 3.186（由原 Program.cs 顶层语句原样搬入，执行顺序见 Program.cs）。
partial class Program
{
    static async Task Part09(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 3.165 斜杠命令单一数据源（CommandRegistry ↔ 候选清单 ↔ /help）
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.165】斜杠命令单一数据源");

        {
            var registry = CommandRegistry.All;

            // ① 基本形状：非空、都以 '/' 开头、大小写不敏感唯一。
            var okRegistryShape165 = registry.Count > 40
                && registry.All(c => c.Name.StartsWith('/') && c.Name.Trim() == c.Name)
                && registry.All(c => c.Summary.Trim().Length > 0 && c.Help.Trim().Length > 0)
                && registry.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == registry.Count;
            Console.WriteLine($"  清单形状与唯一性: {(okRegistryShape165 ? "OK" : "FAIL")}");

            // ② 候选清单必须由注册表投影而来：数量、顺序、参数提示、说明全部一一对应。
            var candidates = InputBuffer.CommandDefinitions;
            var okCandidateParity165 = candidates.Count == registry.Count;
            for (var i = 0; okCandidateParity165 && i < registry.Count; i++)
            {
                okCandidateParity165 = candidates[i].Command == registry[i].Name
                    && candidates[i].Args == registry[i].Args
                    && candidates[i].Description == registry[i].Summary;
            }
            Console.WriteLine($"  候选清单与注册表一一对应: {(okCandidateParity165 ? "OK" : "FAIL")}");

            // ③ 回归：/reset 能执行、/help 里也有，但候选清单曾经漏了它——Tab 补全永远看不到。
            var okResetCandidate165 = InputBuffer.MatchCommands("/res").Any(c => c.Command == "/reset")
                && InputBuffer.MatchCommands("/reset").Any(c => c.Command == "/reset")
                && InputBuffer.MatchCommands("/exit").Any(c => c.Command == "/exit");
            Console.WriteLine($"  /reset 与 /exit 已进候选: {(okResetCandidate165 ? "OK" : "FAIL")}");

            // ④ 归属分类齐全：每条命令都必须说明由谁处理，三组之和等于总数。
            var switchNames165 = CommandRegistry.NamesOf(CommandOwner.Switch);
            var prefixNames165 = CommandRegistry.NamesOf(CommandOwner.Prefix);
            var programNames165 = CommandRegistry.NamesOf(CommandOwner.Program);
            var okOwner165 = switchNames165.Count > 40
                && prefixNames165.Count > 0
                && programNames165.Contains("/exit")
                && switchNames165.Count + prefixNames165.Count + programNames165.Count == registry.Count;
            Console.WriteLine($"  归属分类（switch {switchNames165.Count} / prefix {prefixNames165.Count} / program {programNames165.Count}）: "
                + $"{(okOwner165 ? "OK" : "FAIL")}");

            // ⑤ /help 文本：每条命令都要出现且只出现一次，说明文字与注册表一致，页脚提示仍在。
            var help = CommandRegistry.BuildHelpText();
            var helpLines = help.Split('\n');
            var okHelpNames165 = registry.All(c =>
                helpLines.Count(l => l.StartsWith("  " + c.Name + " ", StringComparison.Ordinal)
                                  || l == "  " + c.Name) == 1);
            var okHelpText165 = registry.All(c => help.Contains(c.Help));
            // 标题走 `* ── 命令 ──` 区块槽，每条命令与页脚都落 `  ` 明细槽（同一条左边界）
            var okHelpFooter165 = help.StartsWith("* ── 命令 ──\n", StringComparison.Ordinal)
                && help.Contains("Enter 发送")
                && help.Contains("  !命令")
                && help.Contains("图片：")
                && !help.EndsWith('\n')
                && help.Split('\n').Where(l => l.Length > 0).All(l => l[..2] is "* " or "  ");
            Console.WriteLine($"  /help 命令齐全且不重复: {(okHelpNames165 ? "OK" : "FAIL")}");
            Console.WriteLine($"  /help 说明与注册表一致: {(okHelpText165 ? "OK" : "FAIL")}");
            Console.WriteLine($"  /help 页脚与结尾: {(okHelpFooter165 ? "OK" : "FAIL")}");

            // ⑥ 对齐：短命令的参数列按显示宽度（中文 2 列）补齐到 HelpColumn 再写说明。
            var skillsLine = helpLines.First(l => l.StartsWith("  /skills ", StringComparison.Ordinal));
            var descAt = skillsLine.IndexOf("列出当前技能", StringComparison.Ordinal);
            var okHelpAlign165 = descAt > 0
                && ContextReport.DisplayWidth(skillsLine[..descAt]) == CommandRegistry.HelpColumn;
            Console.WriteLine($"  参数列按显示宽度对齐: {(okHelpAlign165 ? "OK" : "FAIL")}");

            // ⑦ 回归：/bypass 的说明必须包含「项目外目录授权」——旧文案在加了这个能力之后没更新，
            //    用户照着 /help 以为跳过权限也不放过项目外目录，实际却已经放行。
            var bypass = registry.First(c => c.Name == "/bypass");
            var okBypassDoc165 = bypass.Summary.Contains("项目外目录")
                && bypass.Help.Contains("项目外目录")
                && InputBuffer.CommandDefinitions.First(c => c.Command == "/bypass").Description.Contains("项目外目录");
            Console.WriteLine($"  /bypass 文案含项目外目录授权: {(okBypassDoc165 ? "OK" : "FAIL")}");

            // ⑧ 前缀匹配仍可用（候选只是展示，真正决定能否补全的是 MatchCommands）。
            var okMatch165 = InputBuffer.MatchCommands("/").Count >= registry.Count
                && InputBuffer.MatchCommands("/work").Any(c => c.Command == "/worktree")
                && InputBuffer.MatchCommands("/pr-").Select(c => c.Command).SequenceEqual(new[] { "/pr-comments" })
                && InputBuffer.MatchCommands("/xyzzy").Count == 0;
            Console.WriteLine($"  前缀匹配: {(okMatch165 ? "OK" : "FAIL")}");

            // ⑨ 候选回车的有参/无参分流：有参命令在参数未输入时不能直接提交（/pm 空提交必失败）。
            var pickSkills165 = candidates.First(c => c.Command == "/skills");
            var pickPm165 = candidates.First(c => c.Command == "/pm");
            var pickRewind165 = candidates.First(c => c.Command == "/rewind");
            var pickLearn165 = candidates.First(c => c.Command == "/learn");
            var okArgSubmit165 =
                InputBuffer.ShouldSubmitSuggestion("/skills", pickSkills165)               // 无参 → 提交
                && !InputBuffer.ShouldSubmitSuggestion("/pm", pickPm165)                  // 有参且没参数 → 不提交
                && !InputBuffer.ShouldSubmitSuggestion("/pm ", pickPm165)                 // 只有空格 → 仍不提交
                && InputBuffer.ShouldSubmitSuggestion("/pm list", pickPm165)              // 已补参数 → 提交
                && !InputBuffer.ShouldSubmitSuggestion("/rewind", pickRewind165)
                && InputBuffer.ShouldSubmitSuggestion("/rewind list", pickRewind165)
                && !InputBuffer.ShouldSubmitSuggestion("/learn", pickLearn165)
                && InputBuffer.ShouldSubmitSuggestion("/learn 网络知识 网络问题先查DNS", pickLearn165)
                && InputBuffer.ShouldSubmitSuggestion("/PM list", pickPm165)              // 大小写不敏感
                && InputBuffer.HasTypedArguments("/pm list", "/pm")
                && !InputBuffer.HasTypedArguments("/pm", "/pm")
                && !InputBuffer.HasTypedArguments("/pmx list", "/pm");                    // 前缀相似但非同一命令
            Console.WriteLine($"  候选回车的有参/无参分流: {(okArgSubmit165 ? "OK" : "FAIL")}");

            var okRegistry165 = okRegistryShape165 && okCandidateParity165 && okResetCandidate165
                && okOwner165 && okHelpNames165 && okHelpText165 && okHelpFooter165
                && okHelpAlign165 && okBypassDoc165 && okMatch165 && okArgSubmit165;
            Console.WriteLine($"  【测试 3.165】{(okRegistry165 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.166 交互模式单实例保护（按工作目录隔离的命名互斥体）
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.166】交互模式单实例保护");

        {
            // ① 名称：稳定、大小写/尾部分隔符不敏感、不同目录不同名、只含安全字符。
            var nameUpper166 = SingleInstance.MutexNameFor(@"E:\Repo\Sub");
            var nameLower166 = SingleInstance.MutexNameFor(@"e:\repo\sub\");
            var okNameCase166 = nameUpper166 == nameLower166;
            var okNamePrefix166 = nameUpper166.StartsWith(SingleInstance.NamePrefix, StringComparison.Ordinal)
                && nameUpper166.Length == SingleInstance.NamePrefix.Length + 16
                && nameUpper166.Skip(SingleInstance.NamePrefix.Length).All(Uri.IsHexDigit);
            var okNameDistinct166 = SingleInstance.MutexNameFor(@"E:\RepoA") != SingleInstance.MutexNameFor(@"E:\RepoB");
            var okNormalize166 = SingleInstance.NormalizeScope("  E:\\Repo\\  ") == "e:\\repo"
                && SingleInstance.NormalizeScope(null) == ""
                && SingleInstance.NormalizeScope("   ") == "";
            Console.WriteLine($"  名称归一化/前缀/区分目录: {(okNameCase166 && okNamePrefix166 && okNameDistinct166 && okNormalize166 ? "OK" : "FAIL")}");

            // ② 真实获取：同一个作用域第二次必须是 AlreadyRunning；释放后能重新拿到。
            //    用唯一临时目录做作用域，避免与同时运行的其它 E2E 进程撞锁。
            var scope166 = Path.Combine(Path.GetTempPath(), "skagent-single-" + Guid.NewGuid().ToString("N"));
            var first166 = SingleInstance.TryAcquire(scope166, out var lock166, out var mutexName166);
            var second166 = SingleInstance.TryAcquire(scope166, out var lock166b, out _);
            var okAcquire166 = first166 == SingleInstance.Status.Acquired
                && lock166 is not null && lock166b is null
                && second166 == SingleInstance.Status.AlreadyRunning;
            lock166?.Dispose();
            lock166b?.Dispose();
            var third166 = SingleInstance.TryAcquire(scope166, out var lock166c, out _);
            var okReacquire166 = third166 == SingleInstance.Status.Acquired;
            lock166c?.Dispose();
            Console.WriteLine($"  首次获取/二次拦截/释放后可重取: {(okAcquire166 && okReacquire166 ? "OK" : "FAIL")}（{mutexName166}）");

            // ③ 不同目录互不影响。
            var other166 = SingleInstance.TryAcquire(scope166 + "-other", out var lock166d, out _);
            var okIsolated166 = other166 == SingleInstance.Status.Acquired;
            lock166d?.Dispose();
            Console.WriteLine($"  不同工作目录互不影响: {(okIsolated166 ? "OK" : "FAIL")}");

            // ④ 提示文案要点：说清是交互模式、点名目录、给出出路。
            var text166 = SingleInstance.DescribeAlreadyRunning(@"E:\Repo");
            var okText166 = text166.Contains(@"E:\Repo") && text166.Contains("交互")
                && text166.Contains("-p") && SingleInstance.AlreadyRunningExitCode == 3;
            Console.WriteLine($"  提示文案: {(okText166 ? "OK" : "FAIL")}");

            var okInstance166 = okNameCase166 && okNamePrefix166 && okNameDistinct166 && okNormalize166
                && okAcquire166 && okReacquire166 && okIsolated166 && okText166;
            Console.WriteLine($"  【测试 3.166】{(okInstance166 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.167 诊断日志落盘（--log-file）与超时/输出默认值
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.167】诊断日志落盘与超时/输出默认值");

        {
            var temp167 = Path.Combine(Path.GetTempPath(), "skagent-log-" + Guid.NewGuid().ToString("N"));

            // ① 路径解析（纯函数）：空白 / null → null；相对路径以给定目录为基准；绝对路径原样。
            var baseDir167 = Path.Combine(temp167, "base");
            var rel167 = DebugLog.ResolveLogPath("logs/a.log", baseDir167);
            var abs167 = Path.Combine(temp167, "abs.log");
            var okResolve167 = DebugLog.ResolveLogPath("", baseDir167) is null
                && DebugLog.ResolveLogPath("   ", baseDir167) is null
                && DebugLog.ResolveLogPath(null, baseDir167) is null
                && rel167 == Path.GetFullPath(Path.Combine(baseDir167, "logs", "a.log"))
                && DebugLog.ResolveLogPath(abs167, baseDir167) == Path.GetFullPath(abs167);
            Console.WriteLine($"  路径解析: {(okResolve167 ? "OK" : "FAIL")}");

            // ② 真正落盘：只写启用类别；内容压成一行；文件里带完整日期。
            var log167 = Path.Combine(temp167, "nested", "diag.log");
            DebugLog.Configure(DebugLog.Category.Session, verbose: false, logFilePath: log167);
            DebugLog.Write(DebugLog.Category.Session, "第一行\n第二行\t结束");
            DebugLog.Write(DebugLog.Category.Tool, "这个类别没启用，不应出现");
            DebugLog.VerboseWrite(DebugLog.Category.Session, "非 verbose，不应出现");
            var text167 = File.Exists(log167) ? File.ReadAllText(log167) : "";
            var okSink167 = DebugLog.LogFilePath == Path.GetFullPath(log167)
                && DebugLog.LogFileError is null
                && text167.Contains("诊断日志开始")
                && text167.Contains("[debug:session] 第一行 第二行 结束")
                && !text167.Contains("不应出现")
                && text167.Contains(DateTime.Now.ToString("yyyy-MM-dd"));
            Console.WriteLine($"  落盘/类别过滤/内容压行: {(okSink167 ? "OK" : "FAIL")}");

            // ③ 只给 --log-file 不给 --debug 时默认打开全部类别（否则文件里只有一行文件头）。
            var logAll167 = Path.Combine(temp167, "all.log");
            DebugLog.Configure(DebugLog.Category.None, verbose: false, logFilePath: logAll167);
            DebugLog.Write(DebugLog.Category.Tool, "工具类别应被记录");
            var okImplicitAll167 = DebugLog.Enabled == DebugLog.Category.All
                && File.Exists(logAll167)
                && File.ReadAllText(logAll167).Contains("[debug:tool] 工具类别应被记录");
            Console.WriteLine($"  --log-file 隐含全开: {(okImplicitAll167 ? "OK" : "FAIL")}");

            // ④ 路径不可写时只记原因、不抛异常（父路径是文件 → 无法在其下建目录）。
            var blocker167 = Path.Combine(temp167, "blocker.txt");
            Directory.CreateDirectory(temp167);
            File.WriteAllText(blocker167, "x");
            DebugLog.Configure(DebugLog.Category.Session, verbose: false,
                logFilePath: Path.Combine(blocker167, "sub", "diag.log"));
            var okFailOpen167 = DebugLog.LogFilePath is null && DebugLog.LogFileError is not null;
            Console.WriteLine($"  不可写时降级不抛异常: {(okFailOpen167 ? "OK" : "FAIL")}");

            // ⑤ 命令行解析：分离式与内联式都认，缺值得报错。
            var cli167a = CliOptions.Parse(["-p", "任务", "--log-file", "logs/run.log"]);
            var cli167b = CliOptions.Parse(["-p", "任务", "--log-file=logs/run.log"]);
            var cli167c = CliOptions.Parse(["-p", "任务", "--log-file"]);
            var okCli167 = cli167a.LogFile == "logs/run.log" && cli167b.LogFile == "logs/run.log"
                && cli167c.Error is not null && cli167c.LogFile is null;
            Console.WriteLine($"  命令行解析: {(okCli167 ? "OK" : "FAIL")}");

            // ⑥ 默认值：超时 300s（请求与子代理一致）、输出 16384。
            var defaults167 = new AgentSettings();
            var okDefaults167 = defaults167.TimeoutSeconds == 300
                && defaults167.SubagentTimeoutSeconds == 300
                && SubagentPlugin.DefaultTimeoutSeconds == 300
                && defaults167.MaxTokens == 16384;
            Console.WriteLine($"  超时/输出默认值: {(okDefaults167 ? "OK" : "FAIL")}");

            // 收尾：恢复全局诊断状态，避免影响其后的网关测试。
            DebugLog.Configure(DebugLog.Category.None, verbose: false);
            try { Directory.Delete(temp167, recursive: true); } catch (IOException) { }

            var okLog167 = okResolve167 && okSink167 && okImplicitAll167 && okFailOpen167
                && okCli167 && okDefaults167;
            Console.WriteLine($"  【测试 3.167】{(okLog167 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.168 核心提示词外置（SystemPromptFile）：定位 / 读取 / 换行与回退
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.168】核心提示词外置文件（SystemPromptFile）");
        {
            // ① 仓库自带的 SKAgent.md：必须存在、三处分节齐全，且是真实换行而不是字面量 \n。
            //    这条守着「外置后没人再看，提示词被悄悄删掉半段」。
            //    同时守住改名：旧名 SystemPrompt.md 不能再被默认定位到（否则改回旧名测试仍绿）。
            var promptSourcePath = Path.Combine(root, "SKAgent.md");
            var promptSourceText = SystemPromptFile.Read(promptSourcePath);
            var okPromptSource168 = promptSourceText is not null
                && promptSourceText.Contains("【工作纪律】")
                && promptSourceText.Contains("【行动准则：先分类，直接执行】")
                && promptSourceText.Contains("【工程方法论（核心，所有任务都遵循）】")
                && !promptSourceText.Contains("\\n")
                && SystemPromptFile.DefaultFileName == "SKAgent.md"
                && !File.Exists(Path.Combine(root, "SystemPrompt.md"));
            Console.WriteLine($"  仓库 SKAgent.md（存在/分节/真实换行/旧名已移除）: {(okPromptSource168 ? "OK" : "FAIL")}");

            // ② 换行归一化：CRLF / CR 统一成 LF，首尾空白裁掉。
            var temp168 = Path.Combine(Path.GetTempPath(), "skagent-prompt-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp168);
            var crlfPath = Path.Combine(temp168, "crlf.md");
            File.WriteAllText(crlfPath, "  第一行\r\n第二行\r第三行  ", new UTF8Encoding(false));
            var okNormalize168 = SystemPromptFile.Read(crlfPath) == "第一行\n第二行\n第三行";
            Console.WriteLine($"  CRLF/CR 归一化与裁空白: {(okNormalize168 ? "OK" : "FAIL")}");

            // ③ 定位：绝对路径原样使用；相对名先运行目录、再源码树；都不存在返回 null。
            File.WriteAllText(Path.Combine(temp168, SystemPromptFile.DefaultFileName), "运行目录版本", new UTF8Encoding(false));
            var resolvedRuntime = SystemPromptFile.Resolve(null, temp168, root);
            var resolvedScript = SystemPromptFile.Resolve(null, Path.Combine(temp168, "nowhere"), root);
            var okResolve168 = string.Equals(resolvedRuntime, Path.GetFullPath(Path.Combine(temp168, SystemPromptFile.DefaultFileName)), StringComparison.OrdinalIgnoreCase)
                && string.Equals(SystemPromptFile.Resolve(crlfPath, temp168, root), Path.GetFullPath(crlfPath), StringComparison.OrdinalIgnoreCase)
                && string.Equals(resolvedScript, Path.GetFullPath(promptSourcePath), StringComparison.OrdinalIgnoreCase)
                && SystemPromptFile.Resolve("nope.md", temp168, temp168) is null;
            Console.WriteLine($"  定位（绝对/运行目录优先/源码树回退/缺失）: {(okResolve168 ? "OK" : "FAIL")}");

            // ④ 空内容 / 文件缺失 / 路径为空：一律返回 null，由调用方回退到配置里的 SystemPrompt，绝不抛出。
            var blankPath = Path.Combine(temp168, "blank.md");
            File.WriteAllText(blankPath, "  \r\n \t ", new UTF8Encoding(false));
            var okFallback168 = SystemPromptFile.Read(blankPath) is null
                && SystemPromptFile.Read(Path.Combine(temp168, "missing.md")) is null
                && SystemPromptFile.Read(null) is null
                && SystemPromptFile.Read("") is null;
            Console.WriteLine($"  空内容/缺失/空路径回退: {(okFallback168 ? "OK" : "FAIL")}");

            // ⑤ appsettings.json 里不应再有整段核心提示词（改一句话就要数转义的那套已外置）。
            var appJson168 = File.ReadAllText(Path.Combine(root, "appsettings.json"));
            var okConfigShort168 = appJson168.Contains("\"SystemPrompt\"")
                && !appJson168.Contains("【工程方法论（核心，所有任务都遵循）】");
            Console.WriteLine($"  appsettings.json 仅留简短回退: {(okConfigShort168 ? "OK" : "FAIL")}");

            try { Directory.Delete(temp168, recursive: true); } catch (IOException) { }

            var okPromptFile168 = okPromptSource168 && okNormalize168 && okResolve168 && okFallback168 && okConfigShort168;
            Console.WriteLine($"  【测试 3.168】{(okPromptFile168 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.169 工作目录按 cwd 解析（ProjectRoot 已移除）：树外直接采用 / 脚本树守卫 / sln 探测 /
        //       Claude Code 项目标记（CLAUDE.md·AGENTS.md·.claude·.skagent）/ .git 不认 / 边界判定
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.169】工作目录按启动目录解析（ProjectRoot 已移除）");
        {
            var temp169 = Path.Combine(Path.GetTempPath(), "skagent-cwd-" + Guid.NewGuid().ToString("N"));
            var repo169 = Path.Combine(temp169, "repo");
            var scriptRoot169 = Path.Combine(repo169, "SKAgent");
            var projectCwd169 = Path.Combine(temp169, "other", "Img");
            Directory.CreateDirectory(scriptRoot169);
            Directory.CreateDirectory(projectCwd169);

            // ① 树外启动：cwd 就是工作目录 ——「一份安装服务多个项目」的核心能力。
            var okOutside169 = string.Equals(
                AgentService.ResolveWorkingRoot(scriptRoot169, projectCwd169),
                Path.GetFullPath(projectCwd169), StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"  树外 cwd 直接作工作目录: {(okOutside169 ? "OK" : "FAIL")}");

            // ② 脚本树守卫：cwd 等于 / 位于脚本树内时视为「没指定」，退回探测（此处没有 sln → 脚本目录本身）。
            var okGuard169 = string.Equals(AgentService.ResolveWorkingRoot(scriptRoot169, scriptRoot169),
                                  Path.GetFullPath(scriptRoot169), StringComparison.OrdinalIgnoreCase)
                && string.Equals(AgentService.ResolveWorkingRoot(scriptRoot169, Path.Combine(scriptRoot169, "Core")),
                                  Path.GetFullPath(scriptRoot169), StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"  脚本树内 cwd 走回退: {(okGuard169 ? "OK" : "FAIL")}");

            // ③ 向上找解决方案根：仓库里 `cd SKAgent && dotnet run` 仍按整个仓库工作。
            File.WriteAllText(Path.Combine(repo169, "Demo.slnx"), "<Solution />", new UTF8Encoding(false));
            var okProbe169 = string.Equals(AgentService.ResolveWorkingRoot(scriptRoot169, scriptRoot169),
                Path.GetFullPath(repo169), StringComparison.OrdinalIgnoreCase)
                && string.Equals(AgentService.ResolveWorkingRoot(scriptRoot169, projectCwd169),
                Path.GetFullPath(projectCwd169), StringComparison.OrdinalIgnoreCase); // sln 不抢树外 cwd
            Console.WriteLine($"  向上找解决方案根: {(okProbe169 ? "OK" : "FAIL")}");

            // ③b Claude Code 项目标记：CLAUDE.md / AGENTS.md / .claude/ / .skagent/ 都算项目根。
            //     场景是「本程序装在项目内的子目录」（如 <项目>/.skagent/bin），cwd 落在脚本树里，
            //     必须继续往上认到项目根，而不是把自己那一层当成工作目录。
            var okMarker169 = true;
            var markerCases169 = new (string Name, string Folder, Action<string> Create, string Expected)[]
            {
                ("CLAUDE.md", "claude-md", d => File.WriteAllText(Path.Combine(d, "CLAUDE.md"), "# 约定", new UTF8Encoding(false)), "CLAUDE.md"),
                ("AGENTS.md", "agents-md", d => File.WriteAllText(Path.Combine(d, "AGENTS.md"), "# 约定", new UTF8Encoding(false)), "AGENTS.md"),
                (".claude/", "claude-dir", d => Directory.CreateDirectory(Path.Combine(d, ".claude")), ".claude/"),
                (".skagent/", "skagent-dir", d => Directory.CreateDirectory(Path.Combine(d, ".skagent")), ".skagent/"),
            };
            foreach (var (name, folder, create, expected) in markerCases169)
            {
                var markerRepo169 = Path.Combine(temp169, "marker-" + folder);
                Directory.CreateDirectory(markerRepo169);
                create(markerRepo169);
                var markerScript169 = Path.Combine(markerRepo169, "tools", "SKAgent");
                Directory.CreateDirectory(markerScript169);
                var markerHit169 = AgentService.ResolveWorkingRootDetailed(markerScript169, markerScript169);
                var markerOk169 = string.Equals(markerHit169.Path, Path.GetFullPath(markerRepo169),
                                        StringComparison.OrdinalIgnoreCase)
                    && markerHit169.Marker == expected;
                Console.WriteLine($"  项目标记 {name}: {(markerOk169 ? "OK" : "FAIL")}");
                okMarker169 &= markerOk169;
            }

            // ③c 只有 .git 的目录不算项目根（避免把边界放大到整个大仓库）；结果不应停在这一层。
            var gitOnly169 = Path.Combine(temp169, "git-only");
            Directory.CreateDirectory(Path.Combine(gitOnly169, ".git"));
            var gitScript169 = Path.Combine(gitOnly169, "tools", "SKAgent");
            Directory.CreateDirectory(gitScript169);
            var okGitIgnored169 = !string.Equals(
                AgentService.ResolveWorkingRoot(gitScript169, gitScript169),
                Path.GetFullPath(gitOnly169), StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"  仅 .git 不作项目根: {(okGitIgnored169 ? "OK" : "FAIL")}");

            // ④ 拿不到可用 cwd（空 / 空白 / 非法字符）不抛异常，照常回退到探测结果。
            var okFallback169 = string.Equals(AgentService.ResolveWorkingRoot(scriptRoot169, null),
                                  Path.GetFullPath(repo169), StringComparison.OrdinalIgnoreCase)
                && string.Equals(AgentService.ResolveWorkingRoot(scriptRoot169, "   "),
                                  Path.GetFullPath(repo169), StringComparison.OrdinalIgnoreCase)
                && string.Equals(AgentService.ResolveWorkingRoot(scriptRoot169, "bad\0path"),
                                  Path.GetFullPath(repo169), StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"  空/非法 cwd 回退: {(okFallback169 ? "OK" : "FAIL")}");

            // ⑤ 边界判定 IsSameOrInside：相等 / 子目录 / 末尾分隔符 / 同级前缀（0913 vs 0913x）/ 非法路径。
            var base169 = Path.Combine(temp169, "0913");
            var okBoundary169 = AgentService.IsSameOrInside(base169, base169)
                && AgentService.IsSameOrInside(Path.Combine(base169, "Core"), base169)
                && AgentService.IsSameOrInside(base169 + Path.DirectorySeparatorChar, base169)
                && !AgentService.IsSameOrInside(base169 + "x", base169)
                && !AgentService.IsSameOrInside(Path.Combine(temp169, "other"), base169)
                && !AgentService.IsSameOrInside("bad\0path", base169);
            // Windows 文件系统大小写不敏感，其它平台敏感（与实现口径一致）。
            var okCase169 = !OperatingSystem.IsWindows()
                || (AgentService.IsSameOrInside(base169.ToUpperInvariant(), base169)
                    && AgentService.IsSameOrInside(base169.ToLowerInvariant(), base169));
            Console.WriteLine($"  边界判定（相等/子目录/前缀/大小写）: {(okBoundary169 && okCase169 ? "OK" : "FAIL")}");

            // ⑥ 防回归：ProjectRoot 不再是配置项（属性不存在、appsettings.json 不出现、/config 不列出）。
            var appJson169 = File.ReadAllText(Path.Combine(root, "appsettings.json"));
            var okRemoved169 = typeof(AgentSettings).GetProperty("ProjectRoot") is null
                && !appJson169.Contains("\"ProjectRoot\"")
                && !ConfigEditor.AllKeys().Contains("ProjectRoot");
            Console.WriteLine($"  ProjectRoot 已彻底移除: {(okRemoved169 ? "OK" : "FAIL")}");

            try { Directory.Delete(temp169, recursive: true); } catch (IOException) { }

            var okCwd169 = okOutside169 && okGuard169 && okProbe169 && okMarker169
                && okGitIgnored169 && okFallback169 && okBoundary169 && okCase169 && okRemoved169;
            Console.WriteLine($"  【测试 3.169】{(okCwd169 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.170 资产目录统一到 .skagent/：运行目录 · 脚本目录两级优先 / 旧布局兜底 /
        //       自定义目录名 / 自己的资产目录不算项目根（与项目标记识别不打架）
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.170】五类资产目录统一收在 .skagent/");
        {
            var temp170 = Path.Combine(Path.GetTempPath(), "skagent-assets-" + Guid.NewGuid().ToString("N"));
            var runtime170 = Path.Combine(temp170, "bin", "net10.0");
            var script170 = Path.Combine(temp170, "SKAgent");
            Directory.CreateDirectory(runtime170);
            Directory.CreateDirectory(script170);

            static bool Same170(string a, string b)
                => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

            // ① 四处都没有：回落到旧的「运行目录/<名字>」，调用方可直接创建（/agents new、/pm install）。
            var okFallback170 = Same170(AgentService.ResolveAssetDir(runtime170, script170, "Skills"),
                Path.Combine(runtime170, "Skills"));
            Console.WriteLine($"  都不存在时回落运行目录: {(okFallback170 ? "OK" : "FAIL")}");

            // ② 旧布局两侧都在：运行目录优先（跑的是编出来的那份，不是源码树）。
            Directory.CreateDirectory(Path.Combine(runtime170, "Skills"));
            Directory.CreateDirectory(Path.Combine(script170, "Skills"));
            var okLegacyRuntime170 = Same170(AgentService.ResolveAssetDir(runtime170, script170, "Skills"),
                Path.Combine(runtime170, "Skills"));
            Console.WriteLine($"  旧布局运行目录优先: {(okLegacyRuntime170 ? "OK" : "FAIL")}");

            // ③ 只有脚本目录的旧布局：照样能解析（便携拷贝 / 只带源码树时）。
            Directory.Delete(Path.Combine(runtime170, "Skills"), recursive: true);
            var okLegacyScript170 = Same170(AgentService.ResolveAssetDir(runtime170, script170, "Skills"),
                Path.Combine(script170, "Skills"));
            Console.WriteLine($"  旧布局脚本目录兜底: {(okLegacyScript170 ? "OK" : "FAIL")}");

            // ④ 源码树的 .skagent 一旦存在就整体接管，压过两侧旧布局（不能一半新一半旧）。
            var scriptConsolidated170 = Path.Combine(script170, ".skagent", "Skills");
            Directory.CreateDirectory(scriptConsolidated170);
            var okScriptConsolidated170 = Same170(AgentService.ResolveAssetDir(runtime170, script170, "Skills"),
                scriptConsolidated170);
            Console.WriteLine($"  <脚本目录>/.skagent 优先于旧布局: {(okScriptConsolidated170 ? "OK" : "FAIL")}");

            // ⑤ 运行目录的 .skagent 再优先一层：构建/发布产物说了算。
            var runtimeConsolidated170 = Path.Combine(runtime170, ".skagent", "Skills");
            Directory.CreateDirectory(runtimeConsolidated170);
            var okRuntimeConsolidated170 = Same170(AgentService.ResolveAssetDir(runtime170, script170, "Skills"),
                runtimeConsolidated170);
            Console.WriteLine($"  <运行目录>/.skagent 优先于源码树: {(okRuntimeConsolidated170 ? "OK" : "FAIL")}");

            // ⑥ 五类资产各自独立解析（缺哪类就哪类回落，不会因为 Skills 存在就把 Tool 也指过去）。
            var okAllKinds170 = true;
            foreach (var name in new[] { "Tool", "Commands", "Agents", "Knowledge" })
            {
                var dir = Path.Combine(runtime170, ".skagent", name);
                Directory.CreateDirectory(dir);
                okAllKinds170 &= Same170(AgentService.ResolveAssetDir(runtime170, script170, name), dir);
            }
            Console.WriteLine($"  五类资产各自解析: {(okAllKinds170 ? "OK" : "FAIL")}");

            // ⑦ 目录名可配置（SkillsDir / ToolsDir / OutputStylesDir…）：同一套优先级，不硬编码五个名字。
            var custom170 = Path.Combine(runtime170, ".skagent", "custom-styles");
            Directory.CreateDirectory(custom170);
            var okCustomName170 = Same170(AgentService.ResolveAssetDir(runtime170, script170, "custom-styles"), custom170);
            Console.WriteLine($"  自定义目录名: {(okCustomName170 ? "OK" : "FAIL")}");

            // ⑧ 脚本目录自己的 .skagent/ 只是资产目录，**不能**当项目标记：
            //    否则 SKAgent 源码树会被当成「要开发的项目」，cwd 落在脚本树里时工作根停在自己那一层。
            var repo170 = Path.Combine(temp170, "repo");
            Directory.CreateDirectory(repo170);
            File.WriteAllText(Path.Combine(repo170, "Demo.slnx"), "<Solution />", new UTF8Encoding(false));
            var ownScript170 = Path.Combine(repo170, "tools", "SKAgent");
            Directory.CreateDirectory(Path.Combine(ownScript170, ".skagent", "Skills"));
            var hit170 = AgentService.ResolveWorkingRootDetailed(ownScript170, ownScript170);
            var okOwnAsset170 = Same170(hit170.Path, repo170) && hit170.Marker == "*.slnx";
            Console.WriteLine($"  脚本目录自身 .skagent 不作项目根: {(okOwnAsset170 ? "OK" : "FAIL")}");

            // ⑨ 但**更上层**的 .skagent/（用户真把项目收在这个目录里）仍然算项目标记。
            var markerRepo170 = Path.Combine(temp170, "marker-parent");
            Directory.CreateDirectory(Path.Combine(markerRepo170, ".skagent"));
            var markerScript170 = Path.Combine(markerRepo170, "SKAgent");
            Directory.CreateDirectory(markerScript170);
            var hitMarker170 = AgentService.ResolveWorkingRootDetailed(markerScript170, markerScript170);
            var okParentAsset170 = Same170(hitMarker170.Path, markerRepo170) && hitMarker170.Marker == ".skagent/";
            Console.WriteLine($"  上层 .skagent 仍算项目标记: {(okParentAsset170 ? "OK" : "FAIL")}");

            // ⑩ 只有自己那一层 .skagent、上层什么都没有：回落到脚本目录本身，且不报 .skagent/ 标记。
            var lonely170 = Path.Combine(temp170, "lonely", "SKAgent");
            Directory.CreateDirectory(Path.Combine(lonely170, ".skagent"));
            var hitLonely170 = AgentService.ResolveWorkingRootDetailed(lonely170, lonely170);
            var okLonely170 = Same170(hitLonely170.Path, lonely170) && hitLonely170.Marker is null;
            Console.WriteLine($"  仅自身 .skagent 时回落脚本目录: {(okLonely170 ? "OK" : "FAIL")}");

            // ⑪ 仓库已按新布局组织：SKAgent/.skagent/Skills 存在，且同一函数能解析到它。
            var emptyRuntime170 = Path.Combine(temp170, "empty-runtime");
            Directory.CreateDirectory(emptyRuntime170);
            var repoSkills170 = AgentService.ResolveAssetDir(emptyRuntime170, root, "Skills");
            var okRepoLayout170 = Directory.Exists(Path.Combine(root, ".skagent", "Skills"))
                && Same170(repoSkills170, Path.Combine(root, ".skagent", "Skills"))
                && File.Exists(Path.Combine(repoSkills170, "code-review", "SKILL.md"));
            Console.WriteLine($"  仓库新布局可解析: {(okRepoLayout170 ? "OK" : "FAIL")}");

            try { Directory.Delete(temp170, recursive: true); } catch (IOException) { }

            var okAssets170 = okFallback170 && okLegacyRuntime170 && okLegacyScript170
                && okScriptConsolidated170 && okRuntimeConsolidated170 && okAllKinds170
                && okCustomName170 && okOwnAsset170 && okParentAsset170 && okLonely170 && okRepoLayout170;
            Console.WriteLine($"  【测试 3.170】{(okAssets170 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.171 子进程交互提示识别（InteractivePromptDetector）：命中常见提问 /
        //       不误判正常输出 / 建议含非交互写法 / 新失败文案进 ToolFailure 口径
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.171】子进程交互提示识别（InteractivePromptDetector）");
        {
            // ① 真实事故原文：npx 首次安装依赖时的提问必须命中。
            var npx171 = InteractivePromptDetector.Detect("Need to install the following packages:\n  vite@5\nOk to proceed? (y) ");
            var okNpx171 = npx171 is not null && npx171.Contains("Ok to proceed?");
            Console.WriteLine($"  npx 安装确认命中: {(okNpx171 ? "OK" : "FAIL")} ({npx171 ?? "null"})");

            // ② 各类交互提问都要能认出来。
            var okMarkers171 = InteractivePromptDetector.Detect("Enter password: ") is not null
                && InteractivePromptDetector.Detect("Are you sure you want to continue? [y/N]") is not null
                && InteractivePromptDetector.Detect("Press any key to continue . . .") is not null
                && InteractivePromptDetector.Detect("Username for 'https://example.com': ") is not null;
            Console.WriteLine($"  密码/确认/按键/用户名命中: {(okMarkers171 ? "OK" : "FAIL")}");

            // ③ 正常输出不能误判——打包器进度、普通文案、空串都不该当成提问。
            var okNoFalse171 = InteractivePromptDetector.Detect("? 12 modules transformed.") is null
                && InteractivePromptDetector.Detect("") is null
                && InteractivePromptDetector.Detect(null) is null
                && InteractivePromptDetector.Detect("build completed in 12s") is null;
            Console.WriteLine($"  正常输出不误判: {(okNoFalse171 ? "OK" : "FAIL")}");

            // ④ 只回触发它的那一行，且超长要截断（这行会进上下文，不能整篇倒）。
            var long171 = new string('x', 400) + " Ok to proceed? (y)";
            var hit171 = InteractivePromptDetector.Detect(long171);
            var okClamp171 = hit171 is not null && hit171.Length <= 201 && hit171.EndsWith("…");
            Console.WriteLine($"  只回触发行并截断: {(okClamp171 ? "OK" : "FAIL")} (长度 {hit171?.Length})");

            // ⑤ 建议必须给出可执行的替代写法，且区分前台/后台（后台要先停掉进程）。
            var adviceBg171 = InteractivePromptDetector.Advice("npx vite build");
            var adviceFg171 = InteractivePromptDetector.Advice("npx vite build", background: false);
            var okAdvice171 = adviceBg171.Contains("stop_command") && adviceBg171.Contains("--yes")
                && adviceFg171.Contains("--yes") && !adviceFg171.Contains("stop_command")
                && adviceBg171.Contains("GIT_TERMINAL_PROMPT=0");
            Console.WriteLine($"  建议含非交互写法且前台后台分开: {(okAdvice171 ? "OK" : "FAIL")}");

            // ⑥ 新文案必须被 ToolFailure 判为失败（否则 /stats、终端 ✘、失败护栏全部看不到）。
            var okFailure171 = ToolFailure.IsFailure("wait_command", "后台命令等待交互输入：Ok to proceed? (y)")
                && !ToolFailure.IsFailure("wait_command", "PID 123 仍在运行（已等待 120.0s，到达超时）");
            Console.WriteLine($"  新文案判为失败且不误伤普通超时: {(okFailure171 ? "OK" : "FAIL")}");

            var okPrompt171 = okNpx171 && okMarkers171 && okNoFalse171 && okClamp171 && okAdvice171 && okFailure171;
            Console.WriteLine($"  【测试 3.171】{(okPrompt171 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.172 read_file 重复读取抑制：同区间重复读只回「内容未变」 /
        //       写操作立即失效 / 换区间绕过 / 清空缓存恢复 / 委派期间禁用
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.172】read_file 重复读取抑制");
        {
            var readRoot172 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_ReadCache_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(readRoot172);
            try
            {
                var file172 = Path.Combine(readRoot172, "a.txt");
                File.WriteAllText(file172, "line1\nline2\nline3", new System.Text.UTF8Encoding(false));
                var fs172 = new FileSystemPlugin(readRoot172, approveChanges: false);

                // ① 同文件同区间再读一次：只回提示，不再塞一份正文（省上下文就省在这里）
                var r1_172 = fs172.ReadFile("a.txt");
                var r2_172 = fs172.ReadFile("a.txt");
                var okDup172 = r1_172.Contains("line2")
                    && r2_172.Contains("内容未变") && r2_172.Contains("首行: line1")
                    && !r2_172.Contains("line2") && !r2_172.Contains("line3");
                Console.WriteLine($"  同区间重复读只回提示: {(okDup172 ? "OK" : "FAIL")}");

                // ② 整篇读过之后再要其中一段：全文仍在上文，只回提示——这正是碎片化重读要省掉的那份正文
                //    （实测会话 280 次 read_file / 22 个文件，大量是整篇读完后又读 150-270 行）
                var r3_172 = fs172.ReadFile("a.txt", offset: 2, limit: 1);
                var okFullHit172 = r3_172.Contains("全文已返回过") && r3_172.Contains("第 2 行起也在那份全文里")
                    && !r3_172.Contains("line2") && !r3_172.Contains("line3");
                Console.WriteLine($"  整篇读过后再取子区间只回提示: {(okFullHit172 ? "OK" : "FAIL")}");

                // ②b 没整篇读过时，换区间必须照常返回正文（去重不能妨碍正常分段读取）
                File.WriteAllText(Path.Combine(readRoot172, "b.txt"), "line1\nline2\nline3", new System.Text.UTF8Encoding(false));
                fs172.ReadFile("b.txt", offset: 1, limit: 1);
                var r3b_172 = fs172.ReadFile("b.txt", offset: 2, limit: 1);
                var okRange172 = r3b_172.Contains("line2") && !r3b_172.Contains("内容未变") && !r3b_172.Contains("line3");
                Console.WriteLine($"  分段读后换区间照常返回: {(okRange172 ? "OK" : "FAIL")}");

                // ③ write_file 之后缓存必须失效：否则模型改完还拿旧内容答复自己
                fs172.WriteFile("a.txt", "line1\nline2-changed\nline3");
                var r4_172 = fs172.ReadFile("a.txt");
                var okWrite172 = r4_172.Contains("line2-changed") && !r4_172.Contains("内容未变");
                Console.WriteLine($"  write_file 后立即失效: {(okWrite172 ? "OK" : "FAIL")}");

                // ④ edit_file / append_file / delete_file 同理（delete 后同名重建、连修改时间都还原，
                //    只有真的在删除时清过缓存才不会被误判成「内容未变」）
                //    P1（整篇重复读硬拒绝）：同一实例整篇读满 3 次后会被拒绝。本组验证的是「写后缓存失效」
                //    而非拒绝逻辑，故每组写操作换一个新实例，让整篇读计数从 0 开始。
                var fsEdit172 = new FileSystemPlugin(readRoot172, approveChanges: false);
                fsEdit172.ReadFile("a.txt");
                fsEdit172.EditFile("a.txt", [new FileSystemPlugin.EditOperation { OldText = "line3", NewText = "line3-edited" }]);
                var r5_172 = fsEdit172.ReadFile("a.txt");
                var okEdit172 = r5_172.Contains("line3-edited") && !r5_172.Contains("内容未变");

                var fsAppend172 = new FileSystemPlugin(readRoot172, approveChanges: false);
                fsAppend172.ReadFile("a.txt");
                fsAppend172.AppendFile("a.txt", "line4");
                var r6_172 = fsAppend172.ReadFile("a.txt");
                var okAppend172 = r6_172.Contains("line4") && !r6_172.Contains("内容未变");

                var stamp172 = File.GetLastWriteTimeUtc(file172);
                var fsDelete172 = new FileSystemPlugin(readRoot172, approveChanges: false);
                fsDelete172.ReadFile("a.txt");
                fsDelete172.DeleteFile("a.txt");
                File.WriteAllText(file172, "line1\nline2-changed\nline3-edited\nline4", new System.Text.UTF8Encoding(false));
                File.SetLastWriteTimeUtc(file172, stamp172);
                var r7_172 = fsDelete172.ReadFile("a.txt");
                var okDelete172 = r7_172.Contains("line4") && !r7_172.Contains("内容未变");
                Console.WriteLine($"  edit/append/delete 后立即失效: {(okEdit172 && okAppend172 && okDelete172 ? "OK" : "FAIL")}");

                // ⑤ 上下文被压缩/丢弃：宿主调 InvalidateReadCache 后必须重新给正文
                //    P1：同样换新实例（本组验证缓存清空，整篇读计数需从 0 起）。
                var fsInvalidate172 = new FileSystemPlugin(readRoot172, approveChanges: false);
                fsInvalidate172.ReadFile("a.txt");
                var cached172 = fsInvalidate172.ReadFile("a.txt");
                fsInvalidate172.InvalidateReadCache();
                var r8_172 = fsInvalidate172.ReadFile("a.txt");
                var okInvalidate172 = cached172.Contains("内容未变")
                    && r8_172.Contains("line2-changed") && !r8_172.Contains("内容未变");
                Console.WriteLine($"  清空缓存后恢复全文: {(okInvalidate172 ? "OK" : "FAIL")}");

                // ⑥ 子代理/工作流期间有独立上下文：既不查也不记，且不影响主对话的已有条目
                //    P1：换新实例，避免前面几组的整篇读计数干扰本组判定。
                var fsDelegation172 = new FileSystemPlugin(readRoot172, approveChanges: false);
                var primed172 = fsDelegation172.ReadFile("a.txt");
                string delegated172;
                bool inDelegation172;
                using (FileSystemPlugin.EnterDelegation())
                {
                    inDelegation172 = FileSystemPlugin.InDelegation;
                    delegated172 = fsDelegation172.ReadFile("a.txt");
                }
                var afterDelegation172 = fsDelegation172.ReadFile("a.txt");
                var okDelegation172 = primed172.Contains("line2-changed")
                    && inDelegation172 && !FileSystemPlugin.InDelegation
                    && delegated172.Contains("line2-changed") && !delegated172.Contains("内容未变")
                    && afterDelegation172.Contains("内容未变");
                Console.WriteLine($"  委派期间禁用且不影响主对话: {(okDelegation172 ? "OK" : "FAIL")}");

                var okReadCache172 = okDup172 && okFullHit172 && okRange172 && okWrite172 && okEdit172
                    && okAppend172 && okDelete172 && okInvalidate172 && okDelegation172;
                Console.WriteLine($"  【测试 3.172】{(okReadCache172 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(readRoot172, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.173 设置层「忽略原因」可读化：类型不符只给中文短因（不泄露
        //       JsonException 原文）/ hooks 标注 Claude Code 专用格式 /
        //       未知键仍按名字列出且不虚构原因 / Describe 区分「未应用」与
        //       「未识别的键」（旧文案一律说「忽略 hooks」，让人以为钩子坏了）
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.173】设置层忽略原因可读化");
        {
            var settings173 = new AgentSettings();

            // hooks 在 Claude Code 的 settings.json 里是「事件 → 命令数组」对象，
            // 与我们的 List<ToolHookConfig> 不同形：必须给一句人话，而不是英文异常。
            var json173 = """
            {
              "MaxToolSteps": 77,
              "hooks": { "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "echo hi" } ] } ] },
              "backup": { "enabled": true },
              "nested": 42
            }
            """;
            var layer173 = SettingsLayers.ApplyJson(settings173, "test.json", json173);

            var okApplied173 = settings173.MaxToolSteps == 77 && layer173.Applied.Contains("MaxToolSteps");
            Console.WriteLine($"  合法字段仍然应用: {(okApplied173 ? "OK" : "FAIL")}");

            var hooksIgnored173 = layer173.Ignored.FirstOrDefault(x => x.StartsWith("hooks"));
            var okHooks173 = hooksIgnored173 is not null
                && hooksIgnored173.Contains("Claude Code 专用格式")
                && !hooksIgnored173.Contains("could not be converted");
            Console.WriteLine($"  hooks 给中文短因且不漏异常原文: {(okHooks173 ? "OK" : "FAIL")}");

            var okNoEnglish173 = layer173.Ignored.All(x =>
                !x.Contains("System.Collections.Generic")
                && !x.Contains("JsonException")
                && !x.Contains("LineNumber")
                && !x.Contains("The JSON value"));
            Console.WriteLine($"  忽略清单无英文异常原文: {(okNoEnglish173 ? "OK" : "FAIL")}");

            // 未知键（Claude Code 自己的字段）保持「裸名字」，不编造原因
            var okUnknown173 = layer173.Ignored.Contains("backup") && layer173.Ignored.Contains("nested");
            Console.WriteLine($"  未知键按名字列出且不加原因: {(okUnknown173 ? "OK" : "FAIL")}");

            // Describe 是终端实际打印的那一行：兼容项说「未应用 + 原因」，未知键说「未识别」，
            // 且不能再出现笼统的「忽略 hooks」——那句话让用户以为钩子坏了（钩子实际由独立解析器加载）。
            var described173 = SettingsLayers.Describe(layer173, Directory.GetCurrentDirectory());
            var okDescribe173 = described173.Contains("未应用 hooks（Claude Code 专用格式")
                && described173.Contains("不影响生效")
                && described173.Contains("未识别的键 backup")
                && !described173.Contains("忽略 hooks")
                && !described173.Contains("could not be converted")
                && !described173.Contains("BytePositionInLine");
            Console.WriteLine($"  Describe 输出可读且不误导: {(okDescribe173 ? "OK" : "FAIL")}");

            var ok173 = okApplied173 && okHooks173 && okNoEnglish173 && okUnknown173 && okDescribe173;
            Console.WriteLine($"  【测试 3.173】{(ok173 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.174 压缩摘要新增承载：只读文件的读取范围 + 任务清单当前状态
        //       背景：read_file 70 次里 53 次是重复读，68% 落在压缩边界之后；
        //       清单此前不进摘要，压缩后「做到第几步」只能靠推测。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.174】摘要承载读取范围与任务清单");
        {
            // ① 截断提示 → 一句「读到哪了」（提示原文来自 FileSystemPlugin.SliceForRead）
            var truncated174 = "源码前 2000 行…\n\n[... 已截断：显示第 1-2000 行，共 5321 行。继续读取请用 offset=2001&limit=2000。]";
            var noteTrunc174 = AgentService.DescribeReadCoverage(truncated174, 1);
            var okNoteTrunc174 = noteTrunc174 == "已读 1-2000 / 共 5321 行（未读完）";
            Console.WriteLine($"  截断结果 -> 读取范围: {(okNoteTrunc174 ? "OK" : "FAIL")} [{noteTrunc174}]");

            var noteFull174 = AgentService.DescribeReadCoverage("整篇内容", 1);
            var okNoteFull174 = noteFull174 == AgentService.CompleteReadNote;
            Console.WriteLine($"  未截断 -> 已完整读取: {(okNoteFull174 ? "OK" : "FAIL")}");

            var notePiece174 = AgentService.DescribeReadCoverage("只有一段", 2001);
            var okNotePiece174 = notePiece174 == "已读片段（offset=2001）";
            Console.WriteLine($"  offset>1 且无截断提示 -> 片段: {(okNotePiece174 ? "OK" : "FAIL")} [{notePiece174}]");

            // ② 从消息里抽取读取范围；「已完整读取」是终态，不被之后的分段读取降级
            static ChatMessageContent ReadCall174(string id, string path, int offset)
            {
                var msg = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
                msg.Items.Add(new FunctionCallContent("read_file", "FileSystemPlugin", id,
                    new ToolArguments { ["path"] = path, ["offset"] = offset }));
                return msg;
            }

            static ChatMessageContent ReadResult174(string id, string text) =>
                new FunctionResultContent(
                    new FunctionCallContent("read_file", "FileSystemPlugin", id, new ToolArguments()), text).ToChatMessage();

            var msgs174 = new List<ChatMessageContent>
            {
                ReadCall174("n1", "src/Full.cs", 1),
                ReadResult174("n1", "整篇内容"),
                ReadCall174("n2", "src/Full.cs", 100),
                ReadResult174("n2", "又读了一段"),
                ReadCall174("n3", "src/Big.cs", 1),
                ReadResult174("n3", truncated174),
                ReadCall174("n4", "src/Other.cs", 500),
                ReadResult174("n4", "片段"),
            };
            var notes174 = AgentService.CollectReadNotes(msgs174);
            var okCollect174 = notes174.Count == 3
                && notes174.GetValueOrDefault("src/Full.cs") == AgentService.CompleteReadNote
                && notes174.GetValueOrDefault("src/Big.cs") == "已读 1-2000 / 共 5321 行（未读完）"
                && notes174.GetValueOrDefault("src/Other.cs") == "已读片段（offset=500）";
            Console.WriteLine($"  从消息抽取 + 终态不降级: {(okCollect174 ? "OK" : "FAIL")}");

            // ③ 带说明的清单：路径 — 已读 …；两参重载保持旧输出（E2E 既有调用零改动）
            var formatted174 = AgentService.FormatFileLists(
                new HashSet<string> { "a.html", "b.html" },
                new HashSet<string> { "c.html" },
                new Dictionary<string, string>
                {
                    ["a.html"] = AgentService.CompleteReadNote,
                    ["b.html"] = "已读 1-20 / 共 99 行（未读完）",
                });
            var okFormat174 = formatted174.Contains("<read-files>")
                && formatted174.Contains("a.html — 已完整读取")
                && formatted174.Contains("b.html — 已读 1-20 / 共 99 行（未读完）")
                && formatted174.Contains("<modified-files>")
                && formatted174.Contains("c.html");
            Console.WriteLine($"  清单带读取说明: {(okFormat174 ? "OK" : "FAIL")}");

            var legacyFormat174 = AgentService.FormatFileLists(new HashSet<string> { "a.html" }, new HashSet<string>());
            var okLegacyFormat174 = legacyFormat174.Contains("<read-files>\na.html\n</read-files>")
                && !legacyFormat174.Contains(" — ");
            Console.WriteLine($"  两参重载输出不变: {(okLegacyFormat174 ? "OK" : "FAIL")}");

            // ④ 旧摘要（只有路径）仍能解析：SplitFileEntry 无说明时 Note 为空
            var oldEntry174 = AgentService.SplitFileEntry("a.html");
            var newEntry174 = AgentService.SplitFileEntry("b.html — 已读 1-20 / 共 99 行（未读完）");
            var okSplit174 = oldEntry174.Path == "a.html" && oldEntry174.Note.Length == 0
                && newEntry174.Path == "b.html" && newEntry174.Note == "已读 1-20 / 共 99 行（未读完）";
            Console.WriteLine($"  新旧清单行都能拆: {(okSplit174 ? "OK" : "FAIL")}");

            // ⑤ 上一份摘要的读取说明并回：当前区已有的优先，不把 modified 当 read
            var merged174 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["a.html"] = "已读片段（offset=9）",
            };
            AgentService.MergeReadNotesFromSummary(formatted174, merged174);
            var okMerge174 = merged174.GetValueOrDefault("a.html") == "已读片段（offset=9）"
                && merged174.GetValueOrDefault("b.html") == "已读 1-20 / 共 99 行（未读完）"
                && !merged174.ContainsKey("c.html");
            Console.WriteLine($"  继承上一版读取说明: {(okMerge174 ? "OK" : "FAIL")}");

            // ⑥ 任务清单块：空清单不输出；有清单时标记与内容逐行落地（不用终端边框盒）
            var okEmptyTask174 = AgentService.FormatTaskStates(null).Length == 0
                && AgentService.FormatTaskStates(new List<TodoPlugin.TodoItem>()).Length == 0;
            Console.WriteLine($"  空清单不输出: {(okEmptyTask174 ? "OK" : "FAIL")}");

            var taskBlock174 = AgentService.FormatTaskStates(new List<TodoPlugin.TodoItem>
            {
                new("读接口 JSON", "completed"),
                new("生成模板", "in_progress"),
                new("自检占位符", "pending"),
            });
            var okTaskBlock174 = taskBlock174.Contains("<task-state>")
                && taskBlock174.Contains("- [v] 读接口 JSON")
                && taskBlock174.Contains("- [>] 生成模板")
                && taskBlock174.Contains("- [ ] 自检占位符")
                && taskBlock174.Contains("</task-state>")
                && !taskBlock174.Contains("┌");
            Console.WriteLine($"  任务清单块内容: {(okTaskBlock174 ? "OK" : "FAIL")}");

            // ⑦ 剥离：多轮压缩不叠加，正文保留且幂等
            var withTask174 = "## 【用户目标】\n生成模板" + taskBlock174;
            var stripped174 = AgentService.StripTaskState(withTask174);
            var okStrip174 = !stripped174.Contains("<task-state>")
                && stripped174.Contains("生成模板")
                && AgentService.StripTaskState(stripped174) == stripped174;
            Console.WriteLine($"  剥离任务块且幂等: {(okStrip174 ? "OK" : "FAIL")}");

            // ⑧ 压缩后复用纪律：覆盖 read-files / digests 的用法，且增量摘要不会把它原文带回
            static ChatMessageContent SummaryMsg174(string body) =>
                new(AuthorRole.System, AgentService.SummaryMarker + "（说明文字）\n" + body);

            var withGuidance174 = SummaryMsg174(AgentService.SummaryReuseGuidance + "\n## 【用户目标】\n生成模板");
            var prev174 = AgentService.ExtractPreviousSummary(new List<ChatMessageContent> { withGuidance174 });
            var okGuidance174 = AgentService.SummaryReuseGuidance.Contains("<read-files>")
                && AgentService.SummaryReuseGuidance.Contains("<read-digests>")
                && AgentService.SummaryReuseGuidance.Contains("offset")
                && AgentService.SummaryReuseGuidance.Contains("grep")
                && prev174 is not null
                && !prev174.Contains("【压缩后复用纪律】")
                && prev174.Contains("生成模板");
            Console.WriteLine($"  压缩后复用纪律: {(okGuidance174 ? "OK" : "FAIL")}");

            var noGuidance174 = AgentService.ExtractPreviousSummary(
                new List<ChatMessageContent> { SummaryMsg174("## 【用户目标】\n生成模板") });
            var okPrevOld174 = noGuidance174 == "## 【用户目标】\n生成模板";
            Console.WriteLine($"  无纪律头的旧摘要仍原样取出: {(okPrevOld174 ? "OK" : "FAIL")}");

            var ok174 = okNoteTrunc174 && okNoteFull174 && okNotePiece174 && okCollect174 && okFormat174
                && okLegacyFormat174 && okSplit174 && okMerge174 && okEmptyTask174 && okTaskBlock174 && okStrip174
                && okGuidance174 && okPrevOld174;
            Console.WriteLine($"  【测试 3.174】{(ok174 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.175 验证密度提醒：连续改文件却没构建/测试时注入一次「改完就验证」
        //       背景：实测一次任务文件改动 25 次、构建/测试仅 5 次（≈3.8%），
        //       提示词的「交付前自检」覆盖不了中途连续改动不验证的漂移。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.175】验证密度提醒");
        {
            // ① 写类工具识别：核心写操作 + Plugin.fn 写法 + 大小写；读/执行/验证类不算写
            var okWrite315 = VerifyReminder.IsWriteTool("write_file")
                && VerifyReminder.IsWriteTool("edit_file")
                && VerifyReminder.IsWriteTool("append_file")
                && VerifyReminder.IsWriteTool("delete_file")
                && VerifyReminder.IsWriteTool("copy_file")
                && VerifyReminder.IsWriteTool("replace_in_files")
                && VerifyReminder.IsWriteTool("notebook_edit")
                && VerifyReminder.IsWriteTool("FileSystemPlugin.Write_File")
                && !VerifyReminder.IsWriteTool("read_file")
                && !VerifyReminder.IsWriteTool("grep")
                && !VerifyReminder.IsWriteTool("run_command")
                && !VerifyReminder.IsWriteTool("run_build")
                && !VerifyReminder.IsWriteTool(null);
            Console.WriteLine($"  写类工具识别: {(okWrite315 ? "OK" : "FAIL")}");

            // ② 阈值：未达标不提示；达到与超过都提示
            var okThreshold315 = VerifyReminder.HintFor(0) is null
                && VerifyReminder.HintFor(VerifyReminder.WriteThreshold - 1) is null
                && VerifyReminder.HintFor(VerifyReminder.WriteThreshold) is { } atThreshold
                && atThreshold.Contains(VerifyReminder.WriteThreshold.ToString())
                && VerifyReminder.HintFor(VerifyReminder.WriteThreshold + 4) is { } overThreshold
                && overThreshold.Contains((VerifyReminder.WriteThreshold + 4).ToString());
            Console.WriteLine($"  阈值触发: {(okThreshold315 ? "OK" : "FAIL")}");

            // ③ 文案要点：说清该做什么 + 验证有独立预算（不要为省步数跳过）
            var text315 = VerifyReminder.Format(5);
            var okText315 = text315.Contains("run_build")
                && text315.Contains("run_tests")
                && text315.Contains("独立预算")
                && text315.Contains("不要为省步数跳过验证");
            Console.WriteLine($"  文案含可执行指引: {(okText315 ? "OK" : "FAIL")}");

            // ④ 关键：注入文案必须被 IsInjectedPrompt 认出来（否则压缩会把它当成用户最新指令）
            var okMarker315 = AgentService.IsInjectedPrompt(VerifyReminder.Format(3))
                && AgentService.IsInjectedPrompt(VerifyReminder.Format(99));
            Console.WriteLine($"  注入文案可被识别: {(okMarker315 ? "OK" : "FAIL")}");

            // ⑤ 终端提示带处数，且与模型文案分开（终端不复述整段）
            var console315 = VerifyReminder.ConsoleLine(7);
            var okConsole315 = console315.Contains("7") && console315.Length < text315.Length;
            Console.WriteLine($"  终端提示: {(okConsole315 ? "OK" : "FAIL")}");

            // ⑥ 与验证工具判定同一口径：run_build/run_tests/run_lint 归验证预算、不归写类
            var okCross315 = StepBudget.IsVerificationTool("run_build")
                && StepBudget.IsVerificationTool("BuildPlugin.Run_Tests")
                && !StepBudget.IsVerificationTool("write_file")
                && !VerifyReminder.IsWriteTool("run_lint");
            Console.WriteLine($"  与验证预算口径一致: {(okCross315 ? "OK" : "FAIL")}");

            var ok175 = okWrite315 && okThreshold315 && okText315 && okMarker315 && okConsole315 && okCross315;
            Console.WriteLine($"  【测试 3.175】{(ok175 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.176 重复读取提醒 / edit_file 锚点方案 / todo_read 空清单引导
        //       三条都是「模型原地打转」类问题的运行时提示，不新增工具：
        //       ① 同一区间反复重读 → 指出次数并导向 offset/limit 与 grep
        //       ② 锚点不唯一 → 直接给可执行的下一步（扩展上下文 / 换唯一锚点）
        //       ③ 清单为空 → 反向引导先列计划
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.176】重复读取提醒与失败自助");
        {
            var root176 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_RepeatRead_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root176);
            try
            {
                var file176 = Path.Combine(root176, "a.txt");
                File.WriteAllText(file176, "line1\nline2\nline3", new System.Text.UTF8Encoding(false));
                var fs176 = new FileSystemPlugin(root176, approveChanges: false);

                // ① 首次读无提示；同一区间第 2 次（正文缓存已被清掉，如压缩后重读）必须追加提示，
                //    并明确给出两条替代路径——只说「别重复读」模型并不知道还能怎么做。
                //    P1（整篇重复读硬拒绝）：①②③ 逐次累计会跨过 3 次整篇读，故统一改用同一「分段区间」读取——
                //    分段读不受整篇拒绝影响，而 _readCounts 仍按「路径+区间」累计，提醒节流照样可验证。
                var first176 = fs176.ReadFile("a.txt", offset: 1, limit: 3);
                fs176.InvalidateReadCache();
                var second176 = fs176.ReadFile("a.txt", offset: 1, limit: 3);
                var okNotice176 = first176.Contains("line2") && !first176.Contains("重复读取")
                    && second176.Contains("line2")
                    && second176.Contains("重复读取") && second176.Contains("已读 2 次")
                    && second176.Contains("offset/limit") && second176.Contains("grep");
                Console.WriteLine($"  重复读第 2 次给提示: {(okNotice176 ? "OK" : "FAIL")}");

                // ② 第 2 次之后每 5 次才提醒一次（2/7/12…）：单一长任务里反复读不该把终端和上下文刷满
                fs176.InvalidateReadCache();
                var third176 = fs176.ReadFile("a.txt", offset: 1, limit: 3);
                var seventh176 = "";
                for (var i = 4; i <= 7; i++)
                {
                    fs176.InvalidateReadCache();
                    seventh176 = fs176.ReadFile("a.txt", offset: 1, limit: 3);
                }
                var okSpacing176 = third176.Contains("line2") && !third176.Contains("重复读取")
                    && seventh176.Contains("已读 7 次");
                Console.WriteLine($"  之后每 5 次提醒一次: {(okSpacing176 ? "OK" : "FAIL")}");

                // ③ 清空正文缓存不清计数：压缩后重读正是 74.6% 浪费的来源，清掉计数就再也提醒不了
                fs176.InvalidateReadCache();
                var eighth176 = fs176.ReadFile("a.txt", offset: 1, limit: 3);
                var okCountKeep176 = eighth176.Contains("line2") && !eighth176.Contains("重复读取");
                Console.WriteLine($"  清缓存后计数延续: {(okCountKeep176 ? "OK" : "FAIL")}");

                // ④ 委派期间不计数：子代理的上下文是独立的，它重复读同一段属于正常行为
                File.WriteAllText(Path.Combine(root176, "d.txt"), "x\ny", new System.Text.UTF8Encoding(false));
                string delegated176;
                using (FileSystemPlugin.EnterDelegation())
                {
                    fs176.ReadFile("d.txt");
                    fs176.InvalidateReadCache();
                    delegated176 = fs176.ReadFile("d.txt");
                }
                fs176.InvalidateReadCache();
                var afterDelegated176 = fs176.ReadFile("d.txt");
                fs176.InvalidateReadCache();
                var afterDelegated2_176 = fs176.ReadFile("d.txt");
                var okDelegation176 = !delegated176.Contains("重复读取")
                    && !afterDelegated176.Contains("重复读取")
                    && afterDelegated2_176.Contains("已读 2 次") && afterDelegated2_176.Contains("本文件累计 2 次");
                Console.WriteLine($"  委派期间不计数: {(okDelegation176 ? "OK" : "FAIL")}");

                // ⑤ edit_file 锚点不唯一：报出全部行号之外还要给「怎么改」，且整批拒绝、文件不动
                const string dupBody176 = "alpha\nsame line\nbeta\nsame line\ngamma";
                var dup176 = Path.Combine(root176, "dup.txt");
                File.WriteAllText(dup176, dupBody176, new System.Text.UTF8Encoding(false));
                var edit176 = fs176.EditFile("dup.txt",
                    [new FileSystemPlugin.EditOperation { OldText = "same line", NewText = "changed" }]);
                // 顺序断言（E2E 3.190 只锁了锚点内容）：锚点必须排在「做法」之前。
                // 旧版先讲「向上下各多带 3~5 行」、锚点追加在后，模型读到第一句就照着猜，
                // 算好的锚点等于白给——实测同一处仍要多试两轮。
                var okAnchor176 = edit176.Contains("不唯一")
                    && edit176.Contains("第 2、4 行")
                    && edit176.Contains("最小唯一锚点")
                    && edit176.Contains("不要原样重试")
                    && edit176.IndexOf("最小唯一锚点", StringComparison.Ordinal)
                        < edit176.IndexOf("做法：", StringComparison.Ordinal)
                    && File.ReadAllText(dup176) == dupBody176;
                Console.WriteLine($"  edit_file 锚点不唯一给方案: {(okAnchor176 ? "OK" : "FAIL")}");

                // ⑥ todo_read 空清单：只回「为空」等于什么都没说，要反向引导先列计划
                var todo176 = new TodoPlugin();
                var empty176 = todo176.TodoRead();
                var okTodoEmpty176 = empty176.Contains("任务清单为空")
                    && empty176.Contains("超过 3 步")
                    && empty176.Contains("todo_write");
                Console.WriteLine($"  todo_read 空清单反向引导: {(okTodoEmpty176 ? "OK" : "FAIL")}");

                var ok176 = okNotice176 && okSpacing176 && okCountKeep176 && okDelegation176
                    && okAnchor176 && okTodoEmpty176;
                Console.WriteLine($"  【测试 3.176】{(ok176 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(root176, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.177 只读参考资料锚点 / 空清单升级 / grep 低产出提示
        //       背景（会话 20261105-194019）：压缩后整篇重读只读实体/DTO 24 次；
        //       todo_read 连读 3 次空清单才建清单；同一个词 grep 5 次 + 11 种近义写法。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.177】只读锚点 / 空清单升级 / grep 低产出提示");
        {
            // ① 只读参考路径识别：实体/DTO/接口/类型声明走锚点，普通业务代码不走。
            //    services / controllers / views / pages / store 也在标记内——真实会话里 CustomerService.cs
            //    被整篇读了 5 次，原先的 8 个标记把它挡在外面，压缩后连一条锚点都没留下（P1-3）。
            var okRefPath177 = AgentService.IsReadOnlyReferencePath("Admin/HuaMing.Core/Entites/Sale/Sale_Customer.cs")
                && AgentService.IsReadOnlyReferencePath("Admin\\HuaMing.Application\\Sale\\Dtos\\CustomerDto.cs")
                && AgentService.IsReadOnlyReferencePath("src/api/IServices/ICustomerService.cs")
                && AgentService.IsReadOnlyReferencePath("UI/src/types/api.d.ts")
                && AgentService.IsReadOnlyReferencePath("UI/src/views/Sale/index.vue")
                && AgentService.IsReadOnlyReferencePath("Admin/Sale/Services/SaleService.cs")
                && AgentService.IsReadOnlyReferencePath("Admin/Sale/Controllers/SaleController.cs")
                && AgentService.IsReadOnlyReferencePath("UI/src/store/modules/sale.ts")
                && !AgentService.IsReadOnlyReferencePath("Admin/Program.cs")
                && !AgentService.IsReadOnlyReferencePath("UI/src/main.ts")
                && !AgentService.IsReadOnlyReferencePath("Docs/README.md")
                && !AgentService.IsReadOnlyReferencePath("");
            Console.WriteLine($"  只读参考路径识别: {(okRefPath177 ? "OK" : "FAIL")}");

            // ② 锚点只挑类型声明与字段行（带行号），方法体不进摘要
            const string entity177 = "public class Sale_Customer\n{\n    public long Id { get; set; }\n"
                + "    public string CustomerName { get; set; }\n\n    public void DoWork() { }\n}";
            var digest177 = AgentService.BuildReadDigest(entity177);
            var okDigest177 = digest177.Contains("L1: public class Sale_Customer")
                && digest177.Contains("L3: public long Id { get; set; }")
                && digest177.Contains("L4: public string CustomerName { get; set; }")
                && !digest177.Contains("DoWork");
            Console.WriteLine($"  锚点行号与字段: {(okDigest177 ? "OK" : "FAIL")}");

            // ③ 抽取：只收「读完整篇」的只读参考文件；截断读取、业务文件都不收
            static ChatMessageContent ReadCall177(string id, string path)
            {
                var msg = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
                msg.Items.Add(new FunctionCallContent("read_file", "FileSystemPlugin", id,
                    new ToolArguments { ["path"] = path }));
                return msg;
            }

            static ChatMessageContent ReadResult177(string id, string text) =>
                new FunctionResultContent(
                    new FunctionCallContent("read_file", "FileSystemPlugin", id, new ToolArguments()), text).ToChatMessage();

            var msgs177 = new List<ChatMessageContent>
            {
                ReadCall177("e1", "Core/Entites/Sale_Customer.cs"),
                ReadResult177("e1", entity177),
                ReadCall177("e2", "Core/Entites/Big.cs"),
                ReadResult177("e2", "class Big\n{\n" + new string('x', 10)
                    + "\n\n[... 已截断：显示第 1-2000 行，共 5321 行。继续读取请用 offset=2001&limit=2000。]"),
                ReadCall177("e3", "UI/src/views/Sale/index.vue"),
                ReadResult177("e3", "export default { name: 'Sale' }"),
            };
            var digests177 = AgentService.CollectReadDigests(msgs177);
            var okCollect177 = digests177.Count == 1
                && digests177.ContainsKey("Core/Entites/Sale_Customer.cs")
                && !digests177.ContainsKey("Core/Entites/Big.cs")
                && !digests177.ContainsKey("UI/src/views/Sale/index.vue");
            Console.WriteLine($"  只收完整读取的只读文件: {(okCollect177 ? "OK" : "FAIL")}");

            // ④ 渲染 / 剥离：空不输出；有内容时带说明；剥离后正文保留且幂等
            var okEmptyDigest177 = AgentService.FormatReadDigests(new Dictionary<string, string>()).Length == 0;
            var block177 = AgentService.FormatReadDigests(digests177);
            var okFormat177 = block177.Contains("<read-digests>")
                && block177.Contains("## Core/Entites/Sale_Customer.cs")
                && block177.Contains("L3: public long Id { get; set; }")
                && block177.Contains("不要为它整篇重读");
            var withDigest177 = "## 【用户目标】\n改客户模块" + block177;
            var stripped177 = AgentService.StripReadDigests(withDigest177);
            var okStrip177 = !stripped177.Contains("<read-digests>")
                && stripped177.Contains("改客户模块")
                && AgentService.StripReadDigests(stripped177) == stripped177;
            Console.WriteLine($"  锚点渲染与剥离: {(okEmptyDigest177 && okFormat177 && okStrip177 ? "OK" : "FAIL")}");

            // ⑤ 继承上一版锚点：当前区已有的优先
            var merged177 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["a.cs"] = "L1: 当前",
            };
            AgentService.MergeReadDigestsFromSummary(
                "<read-digests>\n## a.cs\nL1: 旧\n## b.cs\nL1: 继承\n</read-digests>", merged177);
            var okMerge177 = merged177["a.cs"] == "L1: 当前" && merged177["b.cs"] == "L1: 继承";
            Console.WriteLine($"  继承上一版锚点: {(okMerge177 ? "OK" : "FAIL")}");

            // ⑥ 空清单第 2 次读到：不再重复劝，直接给可复制的 JSON 模板
            var todo177 = new TodoPlugin();
            var firstRead177 = todo177.TodoRead();
            var secondRead177 = todo177.TodoRead();
            var okEscalate177 = firstRead177.Contains("超过 3 步") && !firstRead177.Contains("仍为空")
                && secondRead177.Contains("连续第 2 次")
                && secondRead177.Contains("```json")
                && secondRead177.Contains("\"status\": \"in_progress\"");
            // 写入后清零：清空清单再读，第 1 次回到普通文案
            todo177.TodoWrite("[{\"content\":\"步骤一\",\"status\":\"pending\"}]");
            todo177.Clear();
            var afterReset177 = todo177.TodoRead();
            var okReset177 = !afterReset177.Contains("仍为空") && afterReset177.Contains("超过 3 步");
            Console.WriteLine($"  空清单第 2 次升级模板: {(okEscalate177 ? "OK" : "FAIL")}");
            Console.WriteLine($"  写清单后计数清零: {(okReset177 ? "OK" : "FAIL")}");

            // ⑦ grep 低产出：0 条指向 file_outline / glob；1~2 条指向 file_outline；命中充足不加
            var hintZero177 = FileSystemPlugin.GrepLowYieldHint(0);
            var hintSome177 = FileSystemPlugin.GrepLowYieldHint(2);
            var okHint177 = hintZero177.Contains("file_outline") && hintZero177.Contains("glob")
                && hintSome177.Contains("file_outline") && !hintSome177.Contains("glob");
            Console.WriteLine($"  低产出提示文案: {(okHint177 ? "OK" : "FAIL")}");

            var root177 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_GrepYield_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root177);
            try
            {
                File.WriteAllText(Path.Combine(root177, "a.cs"), "class A { int Needle; }", new System.Text.UTF8Encoding(false));
                File.WriteAllText(Path.Combine(root177, "b.cs"), "class B { }", new System.Text.UTF8Encoding(false));
                var fs177 = new FileSystemPlugin(root177, approveChanges: false);

                var low177 = fs177.Grep("Needle", null, "*", 200, true, "content", 0);
                var miss177 = fs177.Grep("NotThere", null, "*", 200, true, "content", 0);
                var filesMiss177 = fs177.Grep("NotThere", null, "*", 200, true, "files", 0);
                var okWired177 = low177.StartsWith("共 1 条匹配") && low177.Contains("file_outline")
                    && miss177.StartsWith("未找到匹配") && miss177.Contains("file_outline")
                    && filesMiss177.StartsWith("未找到匹配") && filesMiss177.Contains("glob");
                Console.WriteLine($"  grep 结果尾部接线: {(okWired177 ? "OK" : "FAIL")}");
                Console.WriteLine($"  首行未被改写（仍可判定失败/正常）: "
                    + $"{(low177.StartsWith("共 1 条匹配") && miss177.StartsWith("未找到匹配") ? "OK" : "FAIL")}");

                var ok177 = okRefPath177 && okDigest177 && okCollect177 && okEmptyDigest177 && okFormat177
                    && okStrip177 && okMerge177 && okEscalate177 && okReset177 && okHint177 && okWired177;
                Console.WriteLine($"  【测试 3.177】{(ok177 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(root177, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.178 P1 固化：压缩空转闸门 / 锚点按比例分配 / 改动文件锚点失效 /
        //       read_file 前置定位引导
        //       背景（会话 20261106-000139）：6 次 meta 压缩里多次是「刚压完又压」；
        //       <read-digests> 从第 3 次起冻结在 6318 字节不再更新；CustomerService.cs
        //       976 行被整篇读 5 次（占全部工具输出 74%）。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.178】压缩空转闸门 / 锚点按比例分配 / 定位前置引导");
        {
            // ① 空转闸门：非手动且待压缩内容过小时跳过；手动 /compact 永不跳过
            var okLowGain178 = AgentService.IsLowGainCompaction(0, force: false)
                && AgentService.IsLowGainCompaction(AgentService.MinCompactGainUnits - 1, force: false)
                && !AgentService.IsLowGainCompaction(AgentService.MinCompactGainUnits, force: false)
                && !AgentService.IsLowGainCompaction(0, force: true)
                && !AgentService.IsLowGainCompaction(500, force: true);
            Console.WriteLine($"  压缩空转闸门: {(okLowGain178 ? "OK" : "FAIL")}");

            // ② 锚点按文件数按比例分配：5 个文件各 40 行时，第 5 个文件不再被整段挤掉
            //    （旧实现前 4 个各占满 40 行 → 160 行用光 → 第 5 个文件一行不写，
            //     看起来就是锚点块冻结在固定字节数）
            static string Digest178(string tag) =>
                string.Join("\n", Enumerable.Range(1, 40).Select(i => $"L{i}: public int {tag}{i} {{ get; set; }}"));

            var five178 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in new[] { "a.cs", "b.cs", "c.cs", "d.cs", "e.cs" })
                five178[name] = Digest178(Path.GetFileNameWithoutExtension(name));

            var block178 = AgentService.FormatReadDigests(five178);
            var okFair178 = five178.Keys.All(k => block178.Contains($"## {k}\n"))
                && block178.Contains("e1")
                && !block178.Contains("个文件的锚点已省略");
            Console.WriteLine($"  锚点按比例分给每个文件: {(okFair178 ? "OK" : "FAIL")}");

            // ③ 单文件仍可独占上限；合计行数不超过 MaxDigestTotalLines
            var one178 = new Dictionary<string, string> { ["only.cs"] = Digest178("F") };
            var oneBlock178 = AgentService.FormatReadDigests(one178);
            var okSingle178 = oneBlock178.Contains("L40:") && !oneBlock178.Contains("另有 40 行未列出");
            var totalLines178 = block178.Split('\n').Count(l => l.StartsWith("L", StringComparison.Ordinal));
            var okCap178 = totalLines178 <= AgentService.MaxDigestTotalLines;
            Console.WriteLine($"  单文件占满上限 / 合计不超上限: {(okSingle178 && okCap178 ? "OK" : "FAIL")}");

            // ④ 本会话改过的文件：锚点失效必须清掉（行号已对不上当前文件），未改动的保留
            var digests178 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Core/Entites/A.cs"] = "L1: old",
                ["Core/Entites/B.cs"] = "L1: keep",
            };
            AgentService.RemoveDigestsForModifiedFiles(digests178, ["core/entites/a.cs"]);
            // 大小写不敏感（Windows 路径），改过的清掉、没改的保留
            var okStale178 = !digests178.ContainsKey("Core/Entites/A.cs")
                && digests178.ContainsKey("Core/Entites/B.cs");
            Console.WriteLine($"  改动文件锚点失效: {(okStale178 ? "OK" : "FAIL")}");

            // ⑤ read_file 前置定位引导：契约里同时给出 grep / file_outline / offset+limit，
            //    且这些文字真的进了系统提示【工具契约】节
            var okContract178 = ToolContracts.TryGet("read_file", out var readContract178)
                && readContract178.Guidelines.Any(g => g.Contains("grep") && g.Contains("file_outline") && g.Contains("offset"))
                && ToolPromptCatalog.BuildSection(["read_file"]).Contains("file_outline");
            Console.WriteLine($"  read_file 先定位后读引导: {(okContract178 ? "OK" : "FAIL")}");

            var ok178 = okLowGain178 && okFair178 && okSingle178 && okCap178
                && okStale178 && okContract178;
            Console.WriteLine($"  【测试 3.178】{(ok178 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.179 P2 固化：整项目类型检查的无关噪声引导
        //       背景（会话 20261106-000139）：模型跑 `npx vue-tsc --noEmit`，退出码 2，
        //       3925 字符的产物全是它没改过的 HR/GoWhere 目录的 TS1003/TS1005，
        //       白烧一步 21 秒后才 grep 发现真正的构建脚本是 `npm run build:prod`。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.179】整项目类型检查噪声引导（vue-tsc 历史报错 → 换项目自己的构建脚本）");
        {
            // 真实会话里的结果片段（逐字取自 20261106-000139 的 tool_result）
            const string vueNoise179 =
                "退出码: 2\r\n标准输出:\n"
                + "src/views/HR/GoWhere/_Components/BusinessTripEditForm.vue(2,72): error TS1003: Identifier expected.\r\n"
                + "src/views/HR/GoWhere/_Components/BusinessTripEditForm.vue(2,77): error TS1005: ',' expected.\r\n"
                + "src/views/HR/GoWhere/_Components/EvectionEditForm.vue(2,89): error TS1136: Property assignment expected.\r\n";

            // ① 命中判定：必须同时有 .vue 报错位置 + TS 解析类错误码
            var okDetect179 = FailureHint.IsProjectTypeCheckNoise(vueNoise179)
                && FailureHint.IsProjectTypeCheckNoise(".vue(2,72): error TS1109")   // 另一种解析错误码
                && !FailureHint.IsProjectTypeCheckNoise(
                    "src/views/HR/GoWhere/A.vue(2,72): 语法错误")                    // 只有位置、没有 TS 码
                && !FailureHint.IsProjectTypeCheckNoise(
                    "src/api/customer.ts(3,5): error TS2322: Type 'string' is not assignable") // 普通 tsc 类型错误
                && !FailureHint.IsProjectTypeCheckNoise("构建成功（退出码 0，用时 5.3s）")
                && !FailureHint.IsProjectTypeCheckNoise(null)
                && !FailureHint.IsProjectTypeCheckNoise("");
            Console.WriteLine($"  噪声形态判定: {(okDetect179 ? "OK" : "FAIL")}");

            // ② For 返回专用建议，且只给一条（Suffix 前缀只出现一次）
            var noiseAdvice179 = FailureHint.For(vueNoise179) ?? "";
            var noiseSuffix179 = FailureHint.Suffix(vueNoise179) ?? "";
            var okAdvice179 = noiseAdvice179 == FailureHint.ProjectTypeCheckAdvice
                && noiseSuffix179.StartsWith(FailureHint.Prefix, StringComparison.Ordinal)
                && noiseSuffix179.IndexOf(FailureHint.Prefix, StringComparison.Ordinal)
                    == noiseSuffix179.LastIndexOf(FailureHint.Prefix, StringComparison.Ordinal);
            Console.WriteLine($"  返回专用建议且只一条: {(okAdvice179 ? "OK" : "FAIL")}");

            // ③ 建议必须可执行：换项目自己的脚本 + 区分「你改过的文件」与「历史噪声」
            var okActionable179 = noiseAdvice179.Contains("package.json")
                && noiseAdvice179.Contains("scripts")
                && noiseAdvice179.Contains("build:prod")
                && noiseAdvice179.Contains("vite build")
                && noiseAdvice179.Contains("无关噪声")
                && noiseAdvice179.Contains("你这次改过");
            Console.WriteLine($"  建议含可执行替代与归属判断: {(okActionable179 ? "OK" : "FAIL")}");

            // ④ 这条结果确实会被判定为失败（否则 FailureHint 在真实链路里根本不会被调用）
            var okFailure179 = ToolFailure.IsFailure("run_command", vueNoise179);
            Console.WriteLine($"  退出码 2 判为失败: {(okFailure179 ? "OK" : "FAIL")}");

            // ⑤ 事前引导已在系统提示里，且与事后建议互补不重复
            var okFront179 = AgentService.FrontendVerifyGuidance.Contains("package.json")
                && AgentService.FrontendVerifyGuidance.Contains("vue-tsc")
                && AgentService.FrontendVerifyGuidance.Contains("历史遗留报错");
            Console.WriteLine($"  事前引导文案: {(okFront179 ? "OK" : "FAIL")}");

            var ok179 = okDetect179 && okAdvice179 && okActionable179 && okFailure179 && okFront179;
            Console.WriteLine($"  【测试 3.179】{(ok179 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.180 行为护栏：侦察预算 / 收尾沉淀 / 摘要去重 / 重复整篇读拒绝 / grep 熔断 / 信号优先
        // 真实会话 20261106-131436：91 步里 60 步（66%）纯侦察，第一次写文件在第 61 步；
        // read_file 62 次只涉及 15 个文件（同一文件被整篇重读多次）；grep 39 次里 20 次低产出、8 次零命中；
        // 交付 7 个文件 +676 行却 note_knowledge 0 次；6 次压缩摘要的「已完成」条目反复重写。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.180】行为护栏（侦察预算 / 收尾沉淀 / 摘要去重 / 重复读拒绝 / grep 熔断 / 信号优先）");

            // ① P0 侦察预算：只在「没有任何写/验证」的批次累计，达到阈值提醒一次
            var okAdvance180 = ReconBudget.Advance(5, 0, false) == 6
                && ReconBudget.Advance(5, 1, false) == 0
                && ReconBudget.Advance(5, 0, true) == 0
                && ReconBudget.Advance(0, 0, false) == 1;
            var okHint180 = ReconBudget.HintFor(ReconBudget.StepThreshold - 1) is null
                && ReconBudget.HintFor(ReconBudget.StepThreshold) is { } hint180
                && hint180.Contains($"连续 {ReconBudget.StepThreshold} 步", StringComparison.Ordinal);
            var okFormat180 = ReconBudget.Format(9).Contains("一处文件都没改", StringComparison.Ordinal)
                && ReconBudget.Format(9).Contains("先落地一版", StringComparison.Ordinal)
                && ReconBudget.ConsoleLine(9).Contains("9 步", StringComparison.Ordinal)
                && ReconBudget.ConsoleLine(9).Length < ReconBudget.Format(9).Length;
            // 注入文案必须能被识别为系统注入，否则下一轮压缩会把它当成「用户最新指令」写进摘要头部
            var okMarker180 = AgentService.IsInjectedPrompt(ReconBudget.Format(9))
                && AgentService.IsInjectedPrompt(ReconBudget.Format(99));
            // 分级升级：计数**不清零**，只在跨窗口（8/16/24…）时提醒，文案逐级加重——
            // 旧版「提醒一次就清零」会让同一句话每 8 步原样重放，实测连说 4 次全被忽略。
            var okEscalate180 = ReconBudget.HintFor(9, 8) is null            // 同窗口内不重复
                && ReconBudget.HintFor(16, 15) is { } escalate180
                && escalate180.Contains("第 2 次提醒", StringComparison.Ordinal)
                && ReconBudget.HintFor(24, 23) is { } forceHint180
                && forceHint180.Contains("只开放写文件类工具", StringComparison.Ordinal)
                && ReconBudget.Level(8) == 0 && ReconBudget.Level(16) == 1 && ReconBudget.Level(24) == 2
                && ReconBudget.Level(999) == 2
                && !ReconBudget.ShouldForceWrite(ReconBudget.HardThreshold - 1)
                && ReconBudget.ShouldForceWrite(ReconBudget.HardThreshold)
                && ReconBudget.ConsoleLine(24).Contains("已只开放写文件类工具一轮", StringComparison.Ordinal)
                // 三级文案都带固定片段，压缩时才不会被当成用户指令
                && ReconBudget.Format(8).Contains("一处文件都没改", StringComparison.Ordinal)
                && ReconBudget.Format(16).Contains("一处文件都没改", StringComparison.Ordinal)
                && ReconBudget.Format(24).Contains("一处文件都没改", StringComparison.Ordinal);
            Console.WriteLine($"  侦察预算（计数/阈值/文案/注入标记/分级强制）: {(okAdvance180 && okHint180 && okFormat180 && okMarker180 && okEscalate180 ? "OK" : "FAIL")}");

            // ② P5 收尾沉淀：present 之后一次 note_knowledge 都没有时，只提醒一次
            var fmt180 = KnowledgeNudge.Format();
            var okShould180 = KnowledgeNudge.ShouldHint(true, false, false)
                && !KnowledgeNudge.ShouldHint(false, false, false)
                && !KnowledgeNudge.ShouldHint(true, true, false)
                && !KnowledgeNudge.ShouldHint(true, false, true);
            var okTool180 = KnowledgeNudge.IsPresentTool("PresentPlugin.present")
                && KnowledgeNudge.IsPresentTool("PRESENT")
                && !KnowledgeNudge.IsPresentTool("present_x")
                && !KnowledgeNudge.IsPresentTool(null)
                && !KnowledgeNudge.IsPresentTool("")
                && KnowledgeNudge.IsNoteTool("KnowledgePlugin.note_knowledge")
                && !KnowledgeNudge.IsNoteTool("read_knowledge");
            var okKnowledge180 = okShould180 && okTool180
                && fmt180.Contains("present", StringComparison.Ordinal)
                && fmt180.Contains("note_knowledge", StringComparison.Ordinal)
                && fmt180.Contains("list_knowledge", StringComparison.Ordinal)
                && fmt180.Contains("只有确实没有任何可复用经验时才跳过", StringComparison.Ordinal)
                && AgentService.IsInjectedPrompt(fmt180)
                && KnowledgeNudge.ConsoleLine().Length < fmt180.Length;
            Console.WriteLine($"  收尾沉淀提醒（present 后必沉淀）: {(okKnowledge180 ? "OK" : "FAIL")}");

            // ③ P4 摘要「已完成」去重：同一条只留首次，规范化覆盖勾选/大小写/空白/尾部标点
            var summary180 =
                "【早期会话摘要】\n【用户目标】X\n### 已完成\n"
                + "- [x] 改了 A.cs\n"
                + "- [x] 改了 A.cs\n"
                + "- [x] 改了 B.cs\n"
                + "- [x] Test OK.\n"
                + "- [x] test ok\n"
                + "- [ ] 没做完\n"
                + "### 进行中\n- [ ] C\n";
            var deduped180 = AgentService.DedupeCompletedItems(summary180);
            var okDedupe180 = deduped180.Split("改了 A.cs").Length - 1 == 1
                && deduped180.Split("Test OK.").Length - 1 == 1
                && deduped180.Contains("### 进行中", StringComparison.Ordinal)
                && deduped180.Contains("- [ ] C", StringComparison.Ordinal)
                && deduped180.Contains("- [ ] 没做完", StringComparison.Ordinal);
            // 没有重复时原样返回（就地返回同一个字符串，不重排格式）
            var clean180 = "### 已完成\n- [x] 只做了一件事\n";
            var okIdentity180 = ReferenceEquals(AgentService.DedupeCompletedItems(clean180), clean180);
            // CRLF 输入保持 CRLF
            var crlfOut180 = AgentService.DedupeCompletedItems("### 已完成\r\n- [x] a\r\n- [x] a\r\n");
            var okCrlf180 = crlfOut180.Contains("\r\n", StringComparison.Ordinal)
                && !crlfOut180.Replace("\r\n", "").Contains('\n');
            // 超过上限只保留最近 MaxCompletedItems 条，并说明省略了多少
            var capIn180 = new StringBuilder("### 已完成\n");
            for (var i180 = 1; i180 <= 35; i180++) capIn180.Append($"- [x] 事项 {i180}\n");
            capIn180.Append("### 下一步\n- 继续\n");
            var capped180 = AgentService.DedupeCompletedItems(capIn180.ToString());
            var capCount180 = capped180.Split('\n')
                .Count(l => l.StartsWith("- [x] ", StringComparison.Ordinal));
            var okCap180 = capCount180 == AgentService.MaxCompletedItems
                && capped180.Contains("（更早的 5 条已完成事项已合并省略）", StringComparison.Ordinal)
                && capped180.Contains("事项 35", StringComparison.Ordinal)
                && !capped180.Contains("事项 5\n", StringComparison.Ordinal)
                && capped180.Contains("### 下一步", StringComparison.Ordinal);
            // 字符预算：条数没超（12 < 30）但每条都很长时也要从最早的开始丢（至少保留最新一条）
            var charCapIn180 = new StringBuilder("### 已完成\n");
            for (var i180 = 1; i180 <= 12; i180++)
                charCapIn180.Append($"- [x] 长条目 {i180} {new string('x', 400)}\n");
            charCapIn180.Append("### 下一步\n- 继续\n");
            var charCapped180 = AgentService.DedupeCompletedItems(charCapIn180.ToString());
            var charCapCount180 = charCapped180.Split('\n')
                .Count(l => l.StartsWith("- [x] ", StringComparison.Ordinal));
            var okCharCap180 = charCapCount180 < 12
                && charCapCount180 >= 1
                && charCapped180.Contains("条已完成事项已合并省略", StringComparison.Ordinal)
                && charCapped180.Contains("长条目 12", StringComparison.Ordinal)
                && !charCapped180.Contains("长条目 1 ", StringComparison.Ordinal)
                && charCapped180.Contains("### 下一步", StringComparison.Ordinal);
            Console.WriteLine($"  摘要已完成项去重/保序/上限/字符/换行: {(okDedupe180 && okIdentity180 && okCrlf180 && okCap180 && okCharCap180 ? "OK" : "FAIL")}");

            // ④ P4 续聊只回放最新一份 meta：历史里多条压缩摘要不能同时进上下文
            var metaOld180 = "{\"role\":\"meta\",\"summary\":\"旧摘要：跑到 A\"}";
            var metaNew180 = "{\"role\":\"meta\",\"summary\":\"新摘要：跑到 C\"}";
            var toolLine180 = "{\"role\":\"tool_call\",\"plugin\":\"FileSystemPlugin\",\"function\":\"write_file\",\"arguments\":{\"path\":\"a.cs\"}}";
            var rebuilt180 = AgentService.RebuildChatHistory([metaOld180, toolLine180, metaNew180]);
            var summaryMsgs180 = rebuilt180
                .Where(m => m.Content is not null && m.Content.Contains(AgentService.SummaryMarker, StringComparison.Ordinal))
                .ToList();
            var okLatestMeta180 = summaryMsgs180.Count == 1
                && summaryMsgs180[0].Content!.Contains("新摘要：跑到 C", StringComparison.Ordinal)
                && !summaryMsgs180[0].Content!.Contains("旧摘要：跑到 A", StringComparison.Ordinal)
                && rebuilt180.Any(m => m.Role == AuthorRole.Assistant && m.Content is not null
                    && m.Content.Contains("【历史工具调用】（此前对话执行过，勿重新执行）", StringComparison.Ordinal)
                    && m.Content.Contains("FileSystemPlugin.write_file", StringComparison.Ordinal));
            Console.WriteLine($"  续聊只回放最新摘要 + 工具账本: {(okLatestMeta180 ? "OK" : "FAIL")}");

            // ⑤ P1 重复整篇读取：第 4 次整篇读直接拒绝；换区间仍然可读
            // 读之间调用 InvalidateReadCache 模拟「上下文压缩清掉正文缓存」：不这么做的话，
            // 文件没变时第 2 次就读到「内容未变」提示，一次真实返回都没有，计数永远到不了阈值。
            // 这份整篇计数**不随压缩清空**，正是它在压缩后兜底。
            var readRoot180 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_FullRead_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(readRoot180);
            var okFullRead180 = false;
            try
            {
                var readPath180 = Path.Combine(readRoot180, "a.txt");
                var fsRead180 = new FileSystemPlugin(readRoot180, approveChanges: false);
                File.WriteAllText(readPath180, "line1\nline2\nline3\n", new System.Text.UTF8Encoding(false));
                var first180 = fsRead180.ReadFile("a.txt");
                fsRead180.InvalidateReadCache();
                var second180 = fsRead180.ReadFile("a.txt");
                fsRead180.InvalidateReadCache();
                var third180 = fsRead180.ReadFile("a.txt");
                fsRead180.InvalidateReadCache();
                // 第 4 次整篇被拒：**文件没变**、只是同一份内容被反复整篇拉（3.324 加的版本感知
                // 不改变这一点）。
                var fourth180 = fsRead180.ReadFile("a.txt");
                // 换区间仍可读（拒绝只封「整篇」这条最贵的路）
                var partial180 = fsRead180.ReadFile("a.txt", null, 2, 1);
                // 文件被重写后是新内容：计数按版本重来，整篇重新可读（会话 20261130-143547
                // 的 density.log 被反复重算，旧逻辑却以「不会带来新信息」拒绝）
                File.WriteAllText(readPath180, "line1\nline2\nline3\n# rev2 always changes\n",
                    new System.Text.UTF8Encoding(false));
                var afterRewrite180 = fsRead180.ReadFile("a.txt");
                okFullRead180 = first180.Contains("line1", StringComparison.Ordinal)
                    && second180.Contains("line1", StringComparison.Ordinal)
                    && third180.Contains("line1", StringComparison.Ordinal)
                    && fourth180.Contains("拒绝重复整篇读取", StringComparison.Ordinal)
                    && fourth180.Contains("本会话已返回过 3 次", StringComparison.Ordinal)
                    && !fourth180.Contains("line1\nline2\nline3", StringComparison.Ordinal)
                    && partial180.Contains("line2", StringComparison.Ordinal)
                    && !partial180.Contains("拒绝重复整篇读取", StringComparison.Ordinal)
                    && afterRewrite180.Contains("# rev2 always changes", StringComparison.Ordinal)
                    && !afterRewrite180.Contains("拒绝重复整篇读取", StringComparison.Ordinal);
            }
            finally
            {
                try { Directory.Delete(readRoot180, recursive: true); } catch { }
            }
            Console.WriteLine($"  第 4 次整篇读被拒、换区间仍可读: {(okFullRead180 ? "OK" : "FAIL")}");

            // ⑥ P2 grep 熔断：同模式同范围判重、写文件后放行、连续低产出升级、命中变多清零、可重置
            var grepRoot180 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_GrepGuard_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(grepRoot180);
            var okGrep180 = false;
            try
            {
                File.WriteAllText(Path.Combine(grepRoot180, "a.cs"), "class A { int Needle; }", new System.Text.UTF8Encoding(false));
                // 必须传真实 journal：判重依据是「该模式上次执行时的改动编号」，null 时永远是 0 → 写文件也不会放行
                var journal180 = new FileChangeJournal();
                var fsGrep180 = new FileSystemPlugin(grepRoot180, approveChanges: false, journal: journal180);
                var g1_180 = fsGrep180.Grep("Needle", null, "*", 200, true, "content", 0);
                var g2_180 = fsGrep180.Grep("Needle", null, "*", 200, true, "content", 0);
                fsGrep180.WriteFile("note.txt", "written\n");
                var g3_180 = fsGrep180.Grep("Needle", null, "*", 200, true, "content", 0);
                var g4_180 = fsGrep180.Grep("Nope1", null, "*", 200, true, "content", 0);
                File.WriteAllText(Path.Combine(grepRoot180, "b.cs"), "Hit\nHit\nHit\n", new System.Text.UTF8Encoding(false));
                var g5_180 = fsGrep180.Grep("Hit", null, "*", 200, true, "content", 0);
                var g6_180 = fsGrep180.Grep("Nope2", null, "*", 200, true, "content", 0);
                fsGrep180.ResetGrepStats();
                var g7_180 = fsGrep180.Grep("Needle", null, "*", 200, true, "content", 0);
                okGrep180 = g1_180.Contains("共 1 条匹配", StringComparison.Ordinal)
                    && g2_180.Contains("该模式本回合已搜索过", StringComparison.Ordinal)
                    && g2_180.Contains("重复同样的搜索不会得到新结果", StringComparison.Ordinal)
                    && g3_180.Contains("共 1 条匹配", StringComparison.Ordinal)
                    && g4_180.Contains("本回合已连续 3 次 grep 低产出", StringComparison.Ordinal)
                    && !g5_180.Contains("提示:", StringComparison.Ordinal)
                    && g6_180.Contains("换关键词反复 grep 通常还是搜不到", StringComparison.Ordinal)
                    && !g6_180.Contains("已连续", StringComparison.Ordinal)
                    && g7_180.Contains("共 1 条匹配", StringComparison.Ordinal);
            }
            finally
            {
                try { Directory.Delete(grepRoot180, recursive: true); } catch { }
            }
            Console.WriteLine($"  grep 判重/低产出熔断/写后放行/重置: {(okGrep180 ? "OK" : "FAIL")}");

            // ⑦ P3 命令输出信号优先：构建类命令先给退出码 + 诊断摘要，原始输出退到尾段
            var sigRoot180 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Signal_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(sigRoot180);
            var okSignal180 = false;
            try
            {
                var cmd180 = new CommandPlugin(sigRoot180, sigRoot180, guardMode: CommandGuardMode.Off);
                // 含 build 关键字 + MSBuild 形式诊断（带错误码，echo 的括号由 cmd 原样输出）
                var sigText180 = await cmd180.RunCommandAsync("echo build err a.cs(1,1): error CS0001: boom", 15000);
                var normalText180 = await cmd180.RunCommandAsync("echo short-ok", 15000);
                var sigAt180 = sigText180.IndexOf("信号:", StringComparison.Ordinal);
                var errAt180 = sigText180.IndexOf("--- 错误 ---", StringComparison.Ordinal);
                var tailAt180 = sigText180.IndexOf("--- 原始输出（尾部 200 行） ---", StringComparison.Ordinal);
                okSignal180 = sigText180.Contains("退出码: 0", StringComparison.Ordinal)
                    && sigText180.Contains("信号: 错误 1 个、警告 0 个", StringComparison.Ordinal)
                    && sigText180.Contains("CS0001", StringComparison.Ordinal)
                    && sigText180.Contains("boom", StringComparison.Ordinal)
                    && sigAt180 > 0 && errAt180 > sigAt180 && tailAt180 > errAt180
                    && !sigText180.Contains("标准输出:", StringComparison.Ordinal)
                    && normalText180.Contains("退出码: 0", StringComparison.Ordinal)
                    && normalText180.Contains("标准输出:", StringComparison.Ordinal)
                    && normalText180.Contains("short-ok", StringComparison.Ordinal)
                    && !normalText180.Contains("信号:", StringComparison.Ordinal);
            }
            finally
            {
                try { Directory.Delete(sigRoot180, recursive: true); } catch { }
            }
            Console.WriteLine($"  构建类命令信号优先/普通命令原样: {(okSignal180 ? "OK" : "FAIL")}");

            // ⑧ P3 纯函数：构建命令识别与诊断提取（含 MSBuild 形式、去重、空输入）
            //    判据是三处共用的一份（压缩摘要 build-state / 命令输出信号优先 / 验证过期提醒），
            //    所以这里既要断言「认得出」也要断言「不误判」——误判会让读一个配置文件就清掉「已过期」。
            var okPure180 = BuildPlugin.LooksLikeBuildCommand("dotnet build")
                && BuildPlugin.LooksLikeBuildCommand("npm test")
                && BuildPlugin.LooksLikeBuildCommand("flutter analyze")
                && !BuildPlugin.LooksLikeBuildCommand("echo hi")
                && !BuildPlugin.LooksLikeBuildCommand(null);

            // ⑧a Node 脚本名按名判：`npm run test:unit` 里没有 "build" 字样、也不是 "npm test" 写法，
            //     旧子串规则必漏；而这些带 `:` 变体的脚本正是 CommandRedirect 放行给 shell 的形态
            var okNodeName180 = BuildPlugin.LooksLikeBuildCommand("npm run build:prod")
                && BuildPlugin.LooksLikeBuildCommand("npm run test:unit")
                && BuildPlugin.LooksLikeBuildCommand("npm run lint:ci")
                && BuildPlugin.LooksLikeBuildCommand("yarn build")
                && BuildPlugin.LooksLikeBuildCommand("pnpm run build")
                && BuildPlugin.LooksLikeBuildCommand("bun test")
                && BuildPlugin.LooksLikeBuildCommand("cmd /c npm run build:prod -- --mode production")
                && BuildPlugin.LooksLikeBuildCommand("CI=1 pnpm --filter web run build")
                && !BuildPlugin.LooksLikeBuildCommand("npm run dev")
                && !BuildPlugin.LooksLikeBuildCommand("npm install")
                && !BuildPlugin.LooksLikeBuildCommand("yarn start")
                && !BuildPlugin.LooksLikeBuildCommand("pnpm typecheck")      // 不是 build/test/lint 变体
                && !BuildPlugin.LooksLikeBuildCommand("npm run typecheck && npm run dev")
                && CommandRedirect.TryRedirect("npm run test:unit") is not null;

            // ⑧b 裸 build 出现在开关值位置不算构建：`git log --grep build` 只是在翻历史，
            //     把它判成构建会让一次普通查询「验证成功」，把已经过期的验证状态清掉
            var okFlagValue180 = BuildPlugin.LooksLikeBuildCommand("dotnet build")
                && BuildPlugin.LooksLikeBuildCommand("echo build err a.cs(1,1): error CS0001: boom")
                && BuildPlugin.LooksLikeBuildCommand("msbuild App.csproj -c Release")
                && BuildPlugin.LooksLikeBuildCommand("gradle build --offline")
                && !BuildPlugin.LooksLikeBuildCommand("git log --grep build")
                && !BuildPlugin.LooksLikeBuildCommand("git log -S build")
                && !BuildPlugin.LooksLikeBuildCommand("git log --grep=build")
                && !BuildPlugin.LooksLikeBuildCommand("grep -r build src/")
                && !BuildPlugin.LooksLikeBuildCommand("tasklist | findstr build")
                // 路径位置的 build 是目录名/文件名，同样不是构建
                && !BuildPlugin.LooksLikeBuildCommand("cat build.log")
                && !BuildPlugin.LooksLikeBuildCommand("dir build")
                && !BuildPlugin.LooksLikeBuildCommand("cd build")
                && !BuildPlugin.LooksLikeBuildCommand("tail -n 50 build/output.txt")
                // 反过来：开关本身就是构建动作的要认（cmake --build）
                && BuildPlugin.LooksLikeBuildCommand("cmake --build . --config Release")
                // pytest 只在真的跑测试时才算：装依赖的命令里也有 "pytest"
                && BuildPlugin.LooksLikeBuildCommand("pytest -q")
                && BuildPlugin.LooksLikeBuildCommand("python -m pytest -k login")
                && !BuildPlugin.LooksLikeBuildCommand("pip install pytest")
                && !BuildPlugin.LooksLikeBuildCommand("pip install pytest-cov");

            // ⑧c 无 build/test 字样的验证命令按词判：clippy / vet / ruff check / tsc；
            //     按词而不是子串，`tsconfig.json` 不会被 "tsc" 误伤
            var okVerb180 = BuildPlugin.LooksLikeBuildCommand("cargo clippy --all-targets")
                && BuildPlugin.LooksLikeBuildCommand("go vet ./...")
                && BuildPlugin.LooksLikeBuildCommand("python -m ruff check .")
                && BuildPlugin.LooksLikeBuildCommand("npx tsc --noEmit")
                && BuildPlugin.LooksLikeBuildCommand("vitest run")
                && !BuildPlugin.LooksLikeBuildCommand("cat tsconfig.json")
                && !BuildPlugin.LooksLikeBuildCommand("dotnet format")        // 裸 format 会改文件
                && BuildPlugin.LooksLikeBuildCommand("dotnet format --verify-no-changes")
                && !BuildPlugin.LooksLikeBuildCommand("start clippy");
            var msbuild180 = "Program.cs(12,5): error CS1002: ; expected [E:\\x\\A.csproj]\n"
                + "Program.cs(12,5): error CS1002: ; expected [E:\\x\\A.csproj]\n"
                + "Program.cs(20,1): warning CS0168: unused [E:\\x\\A.csproj]\n";
            var diags180 = BuildPlugin.ParseDiagnostics(msbuild180);
            var okDiag180 = diags180.Count == 2
                && diags180.Any(d => d.Severity == "error" && d.Code == "CS1002" && d.Line == 12 && d.File.EndsWith("Program.cs", StringComparison.Ordinal))
                && diags180.Any(d => d.Severity == "warning" && d.Code == "CS0168")
                && BuildPlugin.ParseDiagnostics("").Count == 0
                && BuildPlugin.ParseDiagnostics(null).Count == 0;
            var manual180 = new BuildPlugin.Diagnostic("error", "X1", "手动", "a.cs", 1, 1);
            var okManual180 = manual180.Code == "X1" && manual180.File == "a.cs";
            Console.WriteLine($"  构建识别/诊断提取/手工构造: {(okPure180 && okDiag180 && okManual180 ? "OK" : "FAIL")}");
            Console.WriteLine($"  构建识别·Node 脚本名（含 build:prod/test:unit 与放行形态）: {(okNodeName180 ? "OK" : "FAIL")}");
            Console.WriteLine($"  构建识别·裸 build 不在开关值/检索参数位置: {(okFlagValue180 ? "OK" : "FAIL")}");
            Console.WriteLine($"  构建识别·验证动词（clippy/vet/ruff/tsc，不误伤 tsconfig）: {(okVerb180 ? "OK" : "FAIL")}");

            var ok180 = okAdvance180 && okHint180 && okFormat180 && okMarker180 && okEscalate180
                && okKnowledge180
                && okDedupe180 && okIdentity180 && okCrlf180 && okCap180 && okLatestMeta180
                && okFullRead180
                && okGrep180
                && okSignal180 && okPure180 && okNodeName180 && okFlagValue180 && okVerb180 && okDiag180 && okManual180;
            Console.WriteLine($"  【测试 3.180】{(ok180 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.181 计划优先（show_intent 先出计划再改文件 + 规则/执行者字段）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.181】计划优先（未展示计划就连续改文件 → 提醒补计划，含规则与执行者）");

            // ① 工具名识别：支持 Plugin.fn 写法与大小写，其它工具不误判
            var okIntentTool181 = IntentNudge.IsIntentTool("show_intent")
                && IntentNudge.IsIntentTool("IntentionPlugin.show_intent")
                && IntentNudge.IsIntentTool("SHOW_INTENT")
                && IntentNudge.IsIntentTool("  show_intent  ")
                && !IntentNudge.IsIntentTool("write_file")
                && !IntentNudge.IsIntentTool("show_intents")
                && !IntentNudge.IsIntentTool(null)
                && !IntentNudge.IsIntentTool("");
            Console.WriteLine($"  计划工具识别（Plugin.fn/大小写/不误判）: {(okIntentTool181 ? "OK" : "FAIL")}");

            // ② 触发矩阵：够阈值才提醒；已出计划或已提醒过都不再打扰
            var hint181 = IntentNudge.HintFor(false, IntentNudge.WriteThreshold, false);
            var okThreshold181 = IntentNudge.HintFor(false, IntentNudge.WriteThreshold - 1, false) is null
                && hint181 is not null
                && hint181.Contains("show_intent", StringComparison.Ordinal)
                && hint181.Contains("仅查询时计算", StringComparison.Ordinal)
                && hint181.Contains("执行者", StringComparison.Ordinal)
                && IntentNudge.HintFor(true, 99, false) is null
                && IntentNudge.HintFor(false, 99, true) is null;
            Console.WriteLine($"  阈值/已出计划/已提醒不重复: {(okThreshold181 ? "OK" : "FAIL")}");

            // ③ 注入标记已登记：下一轮压缩/回放才不会把系统话说成用户说的
            var okMarker181 = AgentService.IsInjectedPrompt(IntentNudge.Format())
                && !AgentService.IsInjectedPrompt("帮我把这个页面改成选项卡容器");
            Console.WriteLine($"  注入标记可识别: {(okMarker181 ? "OK" : "FAIL")}");

            // ④ show_intent 新增 rules：打印「规则:」行，返回文本不再要求补计划
            var ip181 = new IntentionPlugin();
            var origOut181 = Console.Out;
            var swIntent181 = new StringWriter();
            Console.SetOut(swIntent181);
            string intentRet181, intentEmptyRet181;
            try
            {
                intentRet181 = ip181.ShowIntent(
                    "一个月无跟进自动进公海",
                    "1.加定时任务 2.写状态字段 3.接口",
                    IntentionPlugin.ExecutorKind.NewBackground,
                    "现有 Customer 实体",
                    "LastFollowUpAt>30天 → IsPublicSea=true，由 PublicSeaSweepJob 每日 02:00 写入");
                intentEmptyRet181 = ip181.ShowIntent("改个错别字", "1.直接改", IntentionPlugin.ExecutorKind.UserAction);
            }
            finally
            {
                Console.SetOut(origOut181);
            }
            var intentOut181 = swIntent181.ToString();
            // NewBackground 仍会弹执行者确认框（非交互下取默认 0 号 = 同意），走的是「已确认」措辞；
            // UserAction 走默认的「展示即继续」，返回的是未确认版说明，但仍要提醒补齐时间驱动规则。
            var okRules181 = intentRet181.Contains("用户确认按此计划执行", StringComparison.Ordinal)
                && !intentRet181.Contains("先把每条规则", StringComparison.Ordinal)
                && intentOut181.Contains("  - 规则", StringComparison.Ordinal)
                && intentOut181.Contains("LastFollowUpAt>30天", StringComparison.Ordinal)
                && intentOut181.Contains("PublicSeaSweepJob", StringComparison.Ordinal)
                && intentEmptyRet181.Contains("已向用户展示你的意图与计划", StringComparison.Ordinal)
                && intentEmptyRet181.Contains("由谁在何时写入", StringComparison.Ordinal)
                && intentEmptyRet181.Contains("按计划继续执行", StringComparison.Ordinal);
            Console.WriteLine($"  show_intent rules 参数（打印/返回分流/空规则引导）: {(okRules181 ? "OK" : "FAIL")}");

            var ok181 = okIntentTool181 && okThreshold181 && okMarker181 && okRules181;
            Console.WriteLine($"  【测试 3.181】{(ok181 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.182 结构性压缩（纯工具往返区不调模型摘要）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.182】结构性压缩（工具循环中途的纯往返区直接折叠，含用户消息仍走模型摘要）");

            static ChatMessageContent Msg(AuthorRole role, string text)
                => new(role, text);

            // 典型的中途压缩区：assistant 发起工具调用 + 工具结果，来回若干轮，一条用户消息都没有
            var toolOnly182 = new List<ChatMessageContent>
            {
                Msg(AuthorRole.Assistant, "我先看一下实体定义。"),
                Msg(AuthorRole.Tool, "read_file: public class Sale_Customer { ... }"),
                Msg(AuthorRole.Assistant, "再看服务层。"),
                Msg(AuthorRole.Tool, "read_file: public class CustomerService { ... }"),
                Msg(AuthorRole.Tool, "run_build: 生成成功"),
            };

            // ① 中途 + 纯工具往返 → 折叠（不付模型请求）
            var okFold182 = AgentService.ShouldUseStructuralSummary(true, toolOnly182);
            Console.WriteLine($"  中途纯工具往返 → 折叠: {(okFold182 ? "OK" : "FAIL")}");

            // ② 轮首压缩（midTurn=false）即使全是工具往返也必须走模型摘要：
            //    轮首是用户刚发起的任务边界，摘要要交代「目标/约束/进度」，不能只留确定性块。
            var okTurnHead182 = !AgentService.ShouldUseStructuralSummary(false, toolOnly182);
            Console.WriteLine($"  轮首压缩仍走模型摘要: {(okTurnHead182 ? "OK" : "FAIL")}");

            // ③ 中途但压缩区里有用户消息 → 仍走模型摘要（目标/约束/被推翻的决定只有模型能压）
            var withUser182 = new List<ChatMessageContent>(toolOnly182)
            {
                Msg(AuthorRole.User, "客户超过 1 个月无跟进自动进公海，有报价的享 2 个月保护期"),
            };
            var okUser182 = !AgentService.ShouldUseStructuralSummary(true, withUser182);
            Console.WriteLine($"  含用户消息仍走模型摘要: {(okUser182 ? "OK" : "FAIL")}");

            // ④ 系统消息不算用户消息（压缩区里不会出现系统提示，但判定口径要明确）
            var systemOnly182 = new List<ChatMessageContent>
            {
                Msg(AuthorRole.System, "（系统注入的说明）"),
                Msg(AuthorRole.Tool, "grep: 0 命中"),
            };
            var okSystem182 = AgentService.ShouldUseStructuralSummary(true, systemOnly182)
                && !AgentService.ShouldUseStructuralSummary(true, systemOnly182.Append(Msg(AuthorRole.User, "继续")).ToList());
            Console.WriteLine($"  系统消息不干扰判定/追加用户消息即翻转: {(okSystem182 ? "OK" : "FAIL")}");

            // ⑤ 空区间按纯往返处理（不抛异常、不误判成需要摘要）
            var okEmpty182 = AgentService.ShouldUseStructuralSummary(true, Array.Empty<ChatMessageContent>());
            Console.WriteLine($"  空区间不抛异常: {(okEmpty182 ? "OK" : "FAIL")}");

            var ok182 = okFold182 && okTurnHead182 && okUser182 && okSystem182 && okEmpty182;
            Console.WriteLine($"  【测试 3.182】{(ok182 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.183 工具参数大小写不敏感（edit_file 字段静默丢失的根因回归）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.183】工具参数大小写不敏感（SK 时代默认大小写敏感会把字段静默绑成空串）");

            // 探针与真实的 edit_file 同形（PascalCase 属性），而线上 Schema 与模型写的都是 camelCase。
            const string camel183 = """[{"oldText":"AAA","newText":"BBB"}]""";
            const string pascal183 = """[{"OldText":"AAA","NewText":"BBB"}]""";

            static async Task<string> Invoke183(JsonSerializerOptions? options, string json)
            {
                var k = new ToolRegistry();
                k.Plugins.Add(options is null
                    ? ToolPlugin.FromObject(new EditProbe183())
                    : ToolPlugin.FromObject(new EditProbe183(), options));
                var args = new ToolArguments
                {
                    ["path"] = "a.txt",
                    ["edits"] = JsonSerializer.Deserialize<JsonElement>(json),
                };
                var result = await k.Plugins["EditProbe183"]["edit_file"].InvokeAsync(args);
                return result?.ToString() ?? "";
            }

            var defaultCamel183 = await Invoke183(null, camel183);
            var withOptionsCamel183 = await Invoke183(AgentService.ToolJsonOptions, camel183);
            var withOptionsPascal183 = await Invoke183(AgentService.ToolJsonOptions, pascal183);

            // ① 自写绑定器不传选项时也大小写不敏感（SK 时代这一项断言的是「小写字段静默变成空串」的上游缺陷，
            //    换掉 SK 后改为断言缺陷已不存在）。
            var okDefault183 = defaultCamel183.Contains("OldText=[AAA]") && defaultCamel183.Contains("NewText=[BBB]");
            Console.WriteLine($"  默认选项也接受 camelCase: {(okDefault183 ? "OK" : "FAIL")}（{defaultCamel183}）");

            // ② 生产配置 ToolJsonOptions：两种写法都能正常绑定（修复生效）
            var okCamel183 = withOptionsCamel183.Contains("OldText=[AAA]") && withOptionsCamel183.Contains("NewText=[BBB]");
            var okPascal183 = withOptionsPascal183.Contains("OldText=[AAA]") && withOptionsPascal183.Contains("NewText=[BBB]");
            Console.WriteLine($"  ToolJsonOptions 接受 camelCase: {(okCamel183 ? "OK" : "FAIL")}");
            Console.WriteLine($"  ToolJsonOptions 接受 PascalCase: {(okPascal183 ? "OK" : "FAIL")}");

            // ③ 诊断兜底：只绑上一半时（OldText 空、NewText 有值）必须点名字段名，
            //    而不是只回一句看不出原因的「存在空的 oldText」。
            var dir183 = Path.Combine(Path.GetTempPath(), "skagent-e2e-183-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir183);
            string diag183, bothEmpty183;
            try
            {
                var fs183 = new FileSystemPlugin(dir183);
                File.WriteAllText(Path.Combine(dir183, "a.txt"), "AAA\nBBB\n", new UTF8Encoding(false));
                diag183 = fs183.EditFile("a.txt", [new FileSystemPlugin.EditOperation { OldText = "", NewText = "X" }]);
                bothEmpty183 = fs183.EditFile("a.txt", [new FileSystemPlugin.EditOperation()]);
            }
            finally
            {
                try { Directory.Delete(dir183, recursive: true); } catch { /* 临时目录清理失败不影响结论 */ }
            }

            var okDiag183 = diag183.Contains("编辑未应用") && diag183.Contains("oldText 为空但 newText 有值")
                && diag183.Contains("oldText / newText");
            var okEmpty183 = bothEmpty183.Contains("oldText 与 newText 都为空") && !bothEmpty183.Contains("OldText 为空但 NewText 有值");
            Console.WriteLine($"  半绑定给出字段名诊断: {(okDiag183 ? "OK" : "FAIL")}");
            Console.WriteLine($"  全空给出字段名与用法诊断: {(okEmpty183 ? "OK" : "FAIL")}");

            var ok183 = okDefault183 && okCamel183 && okPascal183 && okDiag183 && okEmpty183;
            Console.WriteLine($"  【测试 3.183】{(ok183 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.184 交付真实性闸门与注入隔离（伪造预算耗尽 / 贴码未落盘 / [系统备注] / 摘要小节 / 侦察期计划提醒）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.184】交付真实性闸门与注入隔离（伪造预算耗尽、贴码未落盘、[系统备注]、摘要小节、侦察期计划提醒）");

            static ChatMessageContent Msg184(AuthorRole role, string text) => new(role, text);

            // ---- ① DeliveryCheck：只在「预算仍有剩余」时才打回 ----
            // 真用尽（或真实注入过耗尽提示）时放行——此时列未完成项、贴代码都是合理的。
            var okDeliveryPass184 = DeliveryCheck.NeedsRetry(null, false, 60, 150) is null
                && DeliveryCheck.NeedsRetry("已完成。", true, 60, 150) is null
                && DeliveryCheck.NeedsRetry("已完成。", false, 150, 150) is null;
            Console.WriteLine($"  预算用尽/已注入耗尽提示 → 放行: {(okDeliveryPass184 ? "OK" : "FAIL")}");

            // 实测 20261106-223346：60/150 步就宣称「本会话工具调用已达上限」，随后把 90 行 C# 甩给用户。
            var hallucinated184 = DeliveryCheck.NeedsRetry(
                "本会话工具调用已达上限，最后两处代码我以可直接粘贴的形式给出。", false, 60, 150);
            var okHallucinated184 = hallucinated184 is { } h
                && h.Prompt.Contains("还剩 90 步", StringComparison.Ordinal)
                && h.Prompt.Contains("write_file", StringComparison.Ordinal)
                && h.ConsoleLine.Contains("声称预算耗尽", StringComparison.Ordinal);
            Console.WriteLine($"  伪造预算耗尽 → 打回并给出真实剩余步数: {(okHallucinated184 ? "OK" : "FAIL")}");

            // 把成品代码贴进正文 + 要求用户自己粘贴 = 没交付（贴进聊天等于没落地）。
            var pastedBody184 = string.Join("\n", Enumerable.Range(1, 21).Select(i => $"var v{i} = {i};"));
            var pasteReply184 = "最后两处代码我贴在这里：\n```csharp\n" + pastedBody184 + "\n```\n请把它粘贴到 CustomerService.cs 里。";
            var pasteDecision184 = DeliveryCheck.NeedsRetry(pasteReply184, false, 60, 150);
            var okPaste184 = pasteDecision184 is { } p
                && p.Prompt.Contains("write_file", StringComparison.Ordinal)
                && p.ConsoleLine.Contains("贴进正文", StringComparison.Ordinal);
            Console.WriteLine($"  大段代码 + 交接措辞 → 要求改用文件工具: {(okPaste184 ? "OK" : "FAIL")}");

            // 同样的代码块但没有任何交接措辞（只是讲解示例）→ 放行，不能误伤正常的技术说明。
            var plainCodeReply184 = "实现思路如下：\n```csharp\n" + pastedBody184 + "\n```\n以上是示例结构。";
            var okPlainCode184 = DeliveryCheck.NeedsRetry(plainCodeReply184, false, 60, 150) is null;
            Console.WriteLine($"  仅有代码块无交接措辞 → 放行: {(okPlainCode184 ? "OK" : "FAIL")}");

            // 单元口径：围栏行计数与「耗尽」语义识别（「还剩 N 步」这类中性描述不算声称耗尽）。
            var okUnits184 = DeliveryCheck.FencedCodeLines("```\na\nb\n```") == 2
                && DeliveryCheck.FencedCodeLines("无围栏") == 0
                && DeliveryCheck.ClaimsExhaustion("工具调用次数已用完")
                && !DeliveryCheck.ClaimsExhaustion("本轮还剩 90 步可用");
            Console.WriteLine($"  围栏计数与耗尽语义: {(okUnits184 ? "OK" : "FAIL")}");

            // ---- ② 打回提示必须被认成系统注入，否则压缩会把它写成「用户要求」----
            var okRetryMarker184 = hallucinated184 is { } hm && AgentService.IsInjectedPrompt(hm.Prompt)
                && pasteDecision184 is { } pm && AgentService.IsInjectedPrompt(pm.Prompt)
                && !AgentService.IsInjectedPrompt("帮我把客户列表按创建时间倒序");
            Console.WriteLine($"  打回提示登记为注入标记: {(okRetryMarker184 ? "OK" : "FAIL")}");

            // ---- ③ RenderMessage：注入的伪用户消息标 [系统备注]，真实用户才标 [用户] ----
            var injectedRender184 = AgentService.RenderMessage(AgentService.InjectedUserMessage(ReconBudget.Format(9)));
            var userRender184 = AgentService.RenderMessage(Msg184(AuthorRole.User, "帮我把这个页面改成选项卡容器"));
            var assistantRender184 = AgentService.RenderMessage(Msg184(AuthorRole.Assistant, "我先看一下实体定义。"));
            var okRender184 = injectedRender184.StartsWith("[系统备注]:", StringComparison.Ordinal)
                && !injectedRender184.Contains("[用户]", StringComparison.Ordinal)
                && userRender184.StartsWith("[用户]:", StringComparison.Ordinal)
                && assistantRender184.StartsWith("[助手]:", StringComparison.Ordinal)
                && AgentService.IsInjectedPrompt(ReconBudget.Format(9))
                && AgentService.IsInjectedPrompt(IntentNudge.Format());
            Console.WriteLine($"  注入消息标 [系统备注] / 真实用户标 [用户]: {(okRender184 ? "OK" : "FAIL")}");

            // ---- ④ 摘要小节校验：截断的摘要缺【下一步】就不能当成功 ----
            var okSummary184 = AgentService.SummaryMaxTokens == 2500
                && AgentService.HasRequiredSections("## 【进度】\n### 已完成\n- [x] 改完 X\n## 【下一步】\n1. 验证")
                && !AgentService.HasRequiredSections("## 【进度】\n### 已完成\n- [x] 改完 X")
                && !AgentService.HasRequiredSections("## 【下一步】\n1. 验证")
                && !AgentService.HasRequiredSections("")
                && !AgentService.HasRequiredSections("   ")
                && !AgentService.HasRequiredSections(null!);
            Console.WriteLine($"  摘要小节校验（缺【进度】/【下一步】即不通过）: {(okSummary184 ? "OK" : "FAIL")}");

            // ---- ⑤ 侦察期计划提醒：跨窗口才提醒，同一窗口不刷屏 ----
            var okReconHint184 = IntentNudge.ReconHintFor(true, false, 99, 0) is null       // 已展示计划
                && IntentNudge.ReconHintFor(false, true, 99, 0) is null                     // 本轮已提醒
                && IntentNudge.ReconHintFor(false, false, 7, 0) is null                     // 未达窗口
                && IntentNudge.ReconHintFor(false, false, 8, 7) is not null                 // 8 → 跨窗口
                && IntentNudge.ReconHintFor(false, false, 9, 8) is null                     // 同窗口不重复
                && IntentNudge.ReconHintFor(false, false, 16, 9) is not null                // 16 → 再跨窗口
                && IntentNudge.ReconConsoleLine().Contains("show_intent", StringComparison.Ordinal);
            Console.WriteLine($"  侦察期计划提醒按窗口触发: {(okReconHint184 ? "OK" : "FAIL")}");

            var ok184 = okDeliveryPass184 && okHallucinated184 && okPaste184 && okPlainCode184
                && okUnits184 && okRetryMarker184 && okRender184 && okSummary184 && okReconHint184;
            Console.WriteLine($"  【测试 3.184】{(ok184 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.185 工具参数不做「还原」（结构化参数写成 JSON 字符串时由绑定器自己处理）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.185】工具参数不做还原（JSON 字符串由绑定器按声明类型解析）");

            var kernel185 = new ToolRegistry();
            kernel185.Plugins.Add(ToolPlugin.FromObject(new EditProbe183(), AgentService.ToolJsonOptions));
            kernel185.Plugins.Add(ToolPlugin.FromObject(new StringArgProbe185()));

            // ① 实参是 **JSON 字符串**、内部字段名 camelCase：绑定器自己就能解析，
            //    调用对象原样进入历史（不再被二次反序列化改写）。
            const string stringCamel185 = """[{"oldText":"AAA","newText":"BBB"}]""";
            var call185 = OpenAiWire.ParseToolCall(
                "call-185", "EditProbe183-edit_file",
                $$"""{"path":"a.txt","edits":{{JsonSerializer.Serialize(stringCamel185)}}}""");
            var okStringCamel185 = call185.Arguments is { } args185
                && args185["edits"] is string s185 && s185 == stringCamel185;
            Console.WriteLine($"  线上字符串形态进历史不改写: {(okStringCamel185 ? "OK" : "FAIL")}");

            // ② 绑定器按声明类型解析后能正常执行（camelCase 与 PascalCase 都行）
            var executed185 = (await kernel185.InvokeAsync(call185)).Result?.ToString() ?? "";
            var okExecuted185 = executed185.Contains("OldText=[AAA]", StringComparison.Ordinal)
                && executed185.Contains("NewText=[BBB]", StringComparison.Ordinal);
            Console.WriteLine($"  camelCase 参数可正常执行: {(okExecuted185 ? "OK" : "FAIL")}（{executed185}）");

            // ③ 原始参数文本被保留，回放时逐字发回（不重新序列化、不转义中文）
            const string raw185 = """{"path":"中文.txt","edits":[{"oldText":"甲","newText":"乙"}]}""";
            var rawCall185 = OpenAiWire.ParseToolCall("c-raw", "EditProbe183-edit_file", raw185);
            var replayed185 = ReplayedArguments(rawCall185);
            var okRaw185 = rawCall185.RawArguments == raw185
                && replayed185 == raw185
                && replayed185.Contains("中文", StringComparison.Ordinal)
                && !replayed185.Contains("\\u", StringComparison.Ordinal);
            Console.WriteLine($"  原始参数原文回放（中文不转义）: {(okRaw185 ? "OK" : "FAIL")}");

            // ④ 拿不到原文（进程内构造）时仍能回放，且中文同样不转义
            var built185 = new FunctionCallContent("edit_file", "EditProbe183", "c-built",
                new ToolArguments { ["path"] = "中文.txt" });
            var builtReplay185 = ReplayedArguments(built185);
            var okBuilt185 = builtReplay185.Contains("中文", StringComparison.Ordinal)
                && !builtReplay185.Contains("\\u", StringComparison.Ordinal)
                && JsonNode.DeepEquals(JsonNode.Parse(builtReplay185), JsonNode.Parse("""{"path":"中文.txt"}"""));
            Console.WriteLine($"  无原文时按字典序列化且不转义中文: {(okBuilt185 ? "OK" : "FAIL")}");

            // ⑤ 名字纠正只换名字，原文照带（否则改写过的调用会把参数回放成另一种写法）
            //     插件名写错（CommandPlugin）→ Repaired 改挂 FileSystemPlugin，原文必须照带
            var renamed185 = ToolNameResolver.Apply(rawCall185,
                ToolNameResolver.Resolve("CommandPlugin", "edit_file",
                    [("FileSystemPlugin", "edit_file")]));
            var okRenamed185 = renamed185.PluginName == "FileSystemPlugin"
                && renamed185.RawArguments == raw185
                && ReplayedArguments(renamed185) == raw185;
            Console.WriteLine($"  改名后原始参数仍原样回放: {(okRenamed185 ? "OK" : "FAIL")}");

            // ⑥ edit_file 的 Schema 字段名与参数说明一致（camelCase）
            var editSchema185 = ToolPlugin.FromObject(new EditProbe183(), AgentService.ToolJsonOptions)["edit_file"].ParametersSchema;
            var okSchema185 = editSchema185.Contains("\"oldText\"", StringComparison.Ordinal)
                && editSchema185.Contains("\"newText\"", StringComparison.Ordinal)
                && !editSchema185.Contains("\"OldText\"", StringComparison.Ordinal);
            Console.WriteLine($"  Schema 字段名为 camelCase: {(okSchema185 ? "OK" : "FAIL")}");

            var ok185 = okStringCamel185 && okExecuted185 && okRaw185 && okBuilt185
                && okRenamed185 && okSchema185;
            Console.WriteLine($"  【测试 3.185】{(ok185 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.186 意图边框续行与失败摘要补全（多行 rules 掉出边框 / 整批拒绝只看得到空冒号）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.186】意图边框续行与失败摘要补全（多行字段保持竖线、首行标注补明细）");

            // ① 多行 rules：续行必须仍带竖线前缀。原先四个字段直接字符串插值输出，
            //    第 2 行起顶格，终端上根本看不出哪几行属于「规则」（实测会话 20261106-223346）。
            var ip186 = new IntentionPlugin();
            var origOut186 = Console.Out;
            var sw186 = new StringWriter();
            Console.SetOut(sw186);
            try
            {
                ip186.ShowIntent(
                    "客户超过30天无跟进自动进公海",
                    "1.加状态字段 2.定时任务 3.划拨接口 4.自检",
                    IntentionPlugin.ExecutorKind.NewBackground,
                    "源项目已有 ExeCustomerPoolRecycle 空实现",
                    "LastFollowUpOn>30天 → InPool=true（定时任务 CustomerPoolJob 写入）\n报价客户 60 天保护期（查询时计算、不落库）\n划拨记录写 Sale_CustomerTransfer");
            }
            finally
            {
                Console.SetOut(origOut186);
            }
            var out186 = sw186.ToString();
            var lines186 = out186.Replace("\r\n", "\n").Split('\n');
            var okWrap186 = out186.Contains("  - 规则", StringComparison.Ordinal)
                && lines186.Any(l => l.StartsWith("    LastFollowUpOn>30天", StringComparison.Ordinal))   // 字段正文缩进 4 列
                && lines186.Any(l => l.StartsWith("    报价客户 60 天保护期", StringComparison.Ordinal))  // 多行逐行缩进，不顶格
                && lines186.Any(l => l.StartsWith("    划拨记录写 Sale_CustomerTransfer", StringComparison.Ordinal))
                // 没有任何顶格行：标题走 `* ` 槽，其余全部落在两列明细槽内
                && lines186.All(l => l.Length == 0 || l.StartsWith("  ", StringComparison.Ordinal)
                                     || l.StartsWith("* ", StringComparison.Ordinal))
                && out186.Contains("  - 计划", StringComparison.Ordinal)
                && lines186.Any(l => l.StartsWith("    1.加状态字段", StringComparison.Ordinal));
            Console.WriteLine($"  多行 rules 续行保持缩进且不顶格: {(okWrap186 ? "OK" : "FAIL")}");

            // ② 单行内容不受影响（既有 3.9 / 3.181 依赖这条形状，这里再钉一次）
            var sw186b = new StringWriter();
            Console.SetOut(sw186b);
            try
            {
                ip186.ShowIntent("目标一句话", "1.读源结构", IntentionPlugin.ExecutorKind.UserAction, "复用一句话");
            }
            finally
            {
                Console.SetOut(origOut186);
            }
            var out186b = sw186b.ToString();
            var okSingle186 = out186b.Contains("  - 目标", StringComparison.Ordinal)
                && out186b.Contains("    目标一句话", StringComparison.Ordinal)
                && out186b.Contains("  - 复用", StringComparison.Ordinal)
                && out186b.Contains("    复用一句话", StringComparison.Ordinal)
                && out186b.Contains("  - 计划", StringComparison.Ordinal)
                && out186b.Contains("    1.读源结构", StringComparison.Ordinal);
            Console.WriteLine($"  单行内容独立成行且缩进: {(okSingle186 ? "OK" : "FAIL")}");

            // ③ 失败摘要补全：首行只有结论 + 冒号时，把紧随的列表项补进摘要。
            //    终端的 `x 编辑文件 — 编辑未应用（整批拒绝，文件未修改）:` 空尾巴由此而来。
            var summary186 = ToolFailure.Summary("编辑未应用（整批拒绝，文件未修改）:\n- 未找到原文片段: var a = 1;\n- 第 2 处也失败");
            var okSummary186 = summary186.Contains("编辑未应用", StringComparison.Ordinal)
                && summary186.Contains("未找到原文片段: var a = 1;", StringComparison.Ordinal)
                && !summary186.Contains("第 2 处也失败", StringComparison.Ordinal);   // 只补第一条，不铺整张清单
            Console.WriteLine($"  整批拒绝摘要带上首条原因: {(okSummary186 ? "OK" : "FAIL")}");

            // ④ 首行不是列表项时不强行拼（YAML/配置风格的 `key:` 不能被粘上下一行）
            var plain186 = ToolFailure.Summary("配置:\n不是列表项");
            var okPlain186 = plain186 == "配置:";
            Console.WriteLine($"  非列表项不被拼接: {(okPlain186 ? "OK" : "FAIL")}");

            // ⑤ 更早的侦察计划提醒：连续 3 批只读仍未 show_intent 就提醒，且早于原有跨窗口闸门。
            var okEarly186 = IntentNudge.EarlyReconHintFor(true, false, 99) is null                 // 已展示计划
                && IntentNudge.EarlyReconHintFor(false, true, 99) is null                            // 本轮已提醒
                && IntentNudge.EarlyReconHintFor(false, false, IntentNudge.EarlyReconThreshold - 1) is null
                && IntentNudge.EarlyReconHintFor(false, false, IntentNudge.EarlyReconThreshold) is { } early186
                && early186.Contains("show_intent", StringComparison.Ordinal)
                && early186.Contains("仅查询时计算", StringComparison.Ordinal)
                && IntentNudge.EarlyReconConsoleLine().Contains("show_intent", StringComparison.Ordinal)
                && IntentNudge.EarlyReconThreshold < ReconBudget.StepThreshold                       // 确实比原窗口更早
                // 原有跨窗口节奏不变（3.184 ⑤ 已锁，这里再确认一次没被新闸门改掉）
                && IntentNudge.ReconHintFor(false, false, 7, 0) is null
                && IntentNudge.ReconHintFor(false, false, ReconBudget.StepThreshold, ReconBudget.StepThreshold - 1) is not null
                && IntentNudge.ReconHintFor(false, false, 9, 8) is null;
            Console.WriteLine($"  提前计划提醒阈值与跨窗口互不影响: {(okEarly186 ? "OK" : "FAIL")}");

            var ok186 = okWrap186 && okSingle186 && okSummary186 && okPlain186 && okEarly186;
            Console.WriteLine($"  【测试 3.186】{(ok186 ? "全部 OK" : "存在失败项")}\n");
        }
    }
}
