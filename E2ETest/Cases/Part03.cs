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

// 离线用例：测试 3.46 – 3.73（由原 Program.cs 顶层语句原样搬入，执行顺序见 Program.cs）。
partial class Program
{
    static void Part03(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 3.46 参数级权限规则（run_command(git commit:*)）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.46】参数级权限规则");

            // ① 条目解析：剥插件前缀但保留模式原文（模式里可能含点）
            var rule1 = ToolPolicy.NormalizeRule("FileSystemPlugin.write_file(**/*.env)");
            var rule2 = ToolPolicy.NormalizeRule("  RUN_COMMAND(git push:*)  ");
            var rule3 = ToolPolicy.NormalizeRule("read_file");
            var okRuleParse = rule1 == "write_file(**/*.env)"
                && rule2 == "RUN_COMMAND(git push:*)"
                && rule3 == "read_file"
                && ToolPolicy.RuleTool(rule1) == "write_file"
                && ToolPolicy.RuleTool(rule3) == "read_file"
                && ToolPolicy.RulePattern(rule1) == "**/*.env"
                && ToolPolicy.RulePattern("run_command()") == "*"
                && ToolPolicy.RulePattern(rule3) is null;

            // ② 模式匹配：* / 前缀:* / 通配 / 大小写不敏感
            var isMatch = (string pattern, string text) => ToolPolicy.CompilePattern(pattern).IsMatch(text);
            var okPattern = isMatch("*", "任意命令")
                && isMatch("git commit:*", "git commit -m x")
                && !isMatch("git commit:*", "git push")
                && isMatch("git *", "git push origin main")
                && isMatch("git status*", "GIT STATUS --short")
                && !isMatch("git status*", "echo ok")
                && isMatch("**/*.env", "config/app.env")
                && isMatch("?.env", "a.env") && !isMatch("?.env", "ab.env");

            // ③ 允许模式：只放行匹配的调用，同一工具其它命令被拦；无主体时退回工具级判定
            var allowPolicy = new ToolPolicy([ "run_command(git status:*)" ], null);
            var allowHit = allowPolicy.IsAllowed("run_command", "git status --short", out _);
            var allowMiss = !allowPolicy.IsAllowed("run_command", "git push origin main", out var allowMsg);
            var allowNoSubject = allowPolicy.IsAllowed("run_command", (string?)null, out _);
            var allowOtherTool = !allowPolicy.IsAllowed("read_file", out _); // 白名单仍只含 run_command
            var okAllowRule = allowHit && allowMiss && allowMsg.Contains("git status:*")
                && allowNoSubject && allowOtherTool
                && allowPolicy.AllowedTools.Contains("run_command(git status:*)");

            // ④ 禁用模式：只拦命中的命令，不把整个工具禁掉；普通工具名仍整体禁用
            var denyPolicy = new ToolPolicy(null, [ "run_command(git push:*)", "delete_file" ]);
            var denyHit = !denyPolicy.IsAllowed("run_command", "git push origin main", out var denyMsg);
            var denyMiss = denyPolicy.IsAllowed("run_command", "git status", out _);
            var denyPlain = !denyPolicy.IsAllowed("delete_file", out _);
            var okDenyRule = denyHit && denyMsg.Contains("run_command(git push:*)")
                && denyMiss && denyPlain && denyPolicy.IsRestricted;

            // ⑤ 参数提取：command / name+args / path / 唯一字符串 / 无
            var subjectCmd = ToolPolicy.ExtractSubject("run_command",
                new Dictionary<string, object?> { ["command"] = " git status " });
            var subjectTool = ToolPolicy.ExtractSubject("run_tool",
                new Dictionary<string, object?> { ["name"] = "ffmpeg", ["args"] = "-i in.mp4" });
            var subjectPath = ToolPolicy.ExtractSubject("write_file",
                new Dictionary<string, object?> { ["path"] = "a/b.env", ["content"] = "x" });
            var subjectSingle = ToolPolicy.ExtractSubject("grep",
                new Dictionary<string, object?> { ["pattern"] = "TODO" });
            var subjectNone = ToolPolicy.ExtractSubject("todo_read", new Dictionary<string, object?>());
            var subjectViaArgs = !new ToolPolicy(null, ["run_command(git push:*)"])
                .IsAllowed("run_command", new Dictionary<string, object?> { ["command"] = "git push" }, out _);
            var okSubject = subjectCmd == "git status"
                && subjectTool == "ffmpeg -i in.mp4"
                && subjectPath == "a/b.env"
                && subjectSingle == "TODO"
                && subjectNone == ""
                && subjectViaArgs;

            // ⑥ 持久化：Add 保留模式、Remove 普通工具名连带清掉参数规则、Merge 去重、保存读取往返
            var permList = PermissionStore.Add([], "RUN_COMMAND(git commit:*)");
            var permDup = PermissionStore.Add(permList, "run_command(git commit:*)");
            var permMixed = PermissionStore.Add(permDup, "read_file");
            var removedByTool = PermissionStore.Remove(permMixed, "run_command");
            var removedExact = PermissionStore.Remove(permMixed, "run_command(git commit:*)");
            var (mergedAllow, _) = PermissionStore.Merge(
                ["run_command(git status:*)"], null,
                new PermissionStore.PermissionRules(["RUN_COMMAND(git status:*)", "grep"], []));
            var permDir = Path.Combine(Path.GetTempPath(), "skagent-argperm-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(permDir);
            var permPath = Path.Combine(permDir, "permissions.json");
            var permOk = PermissionStore.Save(permPath,
                new PermissionStore.PermissionRules(["run_command(git commit:*)"], ["write_file(**/*.env)"]));
            var permLoaded = PermissionStore.Load(permPath);
            var okPersist = permList.SequenceEqual(["RUN_COMMAND(git commit:*)"]) // 规则保留原始大小写
                && permDup.Count == 1
                && removedByTool.SequenceEqual(["read_file"])
                && removedExact.SequenceEqual(["read_file"])
                && mergedAllow.SequenceEqual(["run_command(git status:*)", "grep"])
                && permOk
                && permLoaded.Allowed.SequenceEqual(["run_command(git commit:*)"])
                && permLoaded.Denied.SequenceEqual(["write_file(**/*.env)"]);
            try { Directory.Delete(permDir, recursive: true); } catch { }

            // ⑦ /permissions 解析保留完整规则
            var parsedAllow = AgentService.ParsePermissionCommand(" allow  run_command(git commit:*) ");
            var okPermParse = parsedAllow is { Action: "allow", Tool: "run_command(git commit:*)" };

            Console.WriteLine($"  条目解析: {(okRuleParse ? "OK" : "FAIL")}");
            Console.WriteLine($"  模式匹配: {(okPattern ? "OK" : "FAIL")}");
            Console.WriteLine($"  允许模式闸门: {(okAllowRule ? "OK" : "FAIL")}");
            Console.WriteLine($"  禁用模式闸门: {(okDenyRule ? "OK" : "FAIL")}");
            Console.WriteLine($"  主体参数提取: {(okSubject ? "OK" : "FAIL")}");
            Console.WriteLine($"  持久化与移除: {(okPersist ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令解析: {(okPermParse ? "OK" : "FAIL")}");

            var okArgPerm = okRuleParse && okPattern && okAllowRule && okDenyRule && okSubject && okPersist && okPermParse;
            Console.WriteLine($"  【测试 3.46】{(okArgPerm ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.47 无界面模式（-p/--print 参数解析 + JSON 结果）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.47】无界面模式（命令行参数与 JSON 结果）");

            // ① 基础解析：默认交互 / -p / --print= / 位置参数 / 会话续聊
            var interactive = CliOptions.Parse([]);
            var resumed = CliOptions.Parse(["--resume", "20261024-120000"]);
            var print1 = CliOptions.Parse(["-p", "列出当前目录的文件"]);
            var print2 = CliOptions.Parse(["--print=统计代码行数"]);
            var print3 = CliOptions.Parse(["写一个排序函数", "--print"]);
            var printMissing = CliOptions.Parse(["-p"]);
            var okBasic = interactive.Mode == CliOptions.RunMode.Interactive && interactive.Error is null
                && interactive.ResumeId is null
                && resumed.Mode == CliOptions.RunMode.Interactive
                && resumed.ResumeId == "20261024-120000"
                && print1.Mode == CliOptions.RunMode.Print && print1.Prompt == "列出当前目录的文件"
                && print2.Mode == CliOptions.RunMode.Print && print2.Prompt == "统计代码行数"
                && print3.Mode == CliOptions.RunMode.Print && print3.Prompt == "写一个排序函数"
                && printMissing.Error is not null && printMissing.Error.Contains("-p");

            // ② 输出格式与数值选项（含夹取与错误路径）
            var fmtJson = CliOptions.Parse(["-p", "x", "--output-format", "json"]);
            var fmtText = CliOptions.Parse(["--output-format=TEXT", "-p", "x"]);
            var fmtBad = CliOptions.Parse(["-p", "x", "--output-format", "xml"]);
            var turns12 = CliOptions.Parse(["-p", "x", "--max-turns", "12"]);
            var turnsOver = CliOptions.Parse(["-p", "x", "--max-turns", "999"]);
            var turnsZero = CliOptions.Parse(["-p", "x", "--max-turns", "0"]);
            var turnsBad = CliOptions.Parse(["-p", "x", "--max-turns", "abc"]);
            var tools1 = CliOptions.Parse(["-p", "x", "--allowed-tools", "read_file, write_file grep"]);
            var model1 = CliOptions.Parse(["-p", "x", "--model", " gpt-x "]);
            var modelInline = CliOptions.Parse(["-p", "x", "--model=kimi"]);
            var modelMissing = CliOptions.Parse(["-p", "x", "--model", "--output-format", "json"]);
            var okValues = fmtJson.OutputFormat == "json"
                && fmtText.OutputFormat == "text"
                && fmtBad.Error is not null && fmtBad.Error.Contains("只支持 text")
                && turns12.MaxTurns == 12 && turnsOver.MaxTurns == 500
                && turnsZero.Error is not null && turnsBad.Error is not null
                && turnsZero.Error.Contains("正整数")
                && tools1.AllowedTools is { Length: 3 }
                && tools1.AllowedTools.SequenceEqual(["read_file", "write_file", "grep"])
                && model1.Model == "gpt-x" && modelInline.Model == "kimi"
                && modelMissing.Error is not null && modelMissing.Error.Contains("缺少取值")
                && modelMissing.OutputFormat == "json"; // 缺值不吞掉后面的选项，其余参数仍被解析

            // ③ 帮助 / 未知参数 / 交互模式多余位置参数 / 用法文本
            var help = CliOptions.Parse(["-h"]);
            var helpLong = CliOptions.Parse(["--help"]);
            var unknown = CliOptions.Parse(["--bogus"]);
            var stray = CliOptions.Parse(["随便一句话"]);
            var usage = CliOptions.Usage();
            var okMisc = help.ShowHelp && helpLong.ShowHelp
                && unknown.Error is not null && unknown.Error.Contains("未知参数")
                && stray.Error is not null && stray.Error.Contains("无法识别的参数")
                && usage.Contains("-p, --print") && usage.Contains("--output-format")
                && usage.Contains("退出码");

            // ④ Apply：命令行覆盖写进配置（Model 只在给了值时覆盖）
            var applySettings = new AgentSettings { MaxToolSteps = 50, Model = "base-model" };
            CliOptions.Parse(["-p", "x", "--max-turns", "7", "--allowed-tools", "read_file",
                "--model", "cli-model"]).Apply(applySettings);
            var noopSettings = new AgentSettings { MaxToolSteps = 50, Model = "base-model" };
            CliOptions.Parse(["-p", "x"]).Apply(noopSettings);
            var okApply = applySettings.MaxToolSteps == 7
                && applySettings.AllowedTools.SequenceEqual(["read_file"])
                && applySettings.Model == "cli-model"
                && noopSettings.MaxToolSteps == 50 && noopSettings.Model == "base-model"
                && noopSettings.AllowedTools.Length == 0;

            // ⑤ JSON 结果：字段命名/数值/中文不转义；错误分支不带费用
            var usageSample = new TokenUsage(PromptTokens: 10, CompletionTokens: 20,
                CachedTokens: 3, ReasoningTokens: 4, Requests: 2);
            var jsonOk = CliOptions.FormatJson("你好，任务完成", "sid-1", "m-1", usageSample, 0.0012m, false);
            var jsonErr = CliOptions.FormatJson("", null, "m-2", TokenUsage.Zero, null, true, "网关不可用");
            using var docOk = JsonDocument.Parse(jsonOk);
            using var docErr = JsonDocument.Parse(jsonErr);
            var okJson = docOk.RootElement.GetProperty("type").GetString() == "result"
                && docOk.RootElement.GetProperty("subtype").GetString() == "success"
                && !docOk.RootElement.GetProperty("is_error").GetBoolean()
                && docOk.RootElement.GetProperty("result").GetString() == "你好，任务完成"
                && docOk.RootElement.GetProperty("session_id").GetString() == "sid-1"
                && docOk.RootElement.GetProperty("model").GetString() == "m-1"
                && docOk.RootElement.GetProperty("usage").GetProperty("input_tokens").GetInt32() == 10
                && docOk.RootElement.GetProperty("usage").GetProperty("output_tokens").GetInt32() == 20
                && docOk.RootElement.GetProperty("usage").GetProperty("total_tokens").GetInt32() == 30
                && docOk.RootElement.GetProperty("usage").GetProperty("cache_read_input_tokens").GetInt32() == 3
                && docOk.RootElement.GetProperty("usage").GetProperty("reasoning_tokens").GetInt32() == 4
                && docOk.RootElement.GetProperty("usage").GetProperty("requests").GetInt32() == 2
                && docOk.RootElement.GetProperty("total_cost_usd").GetDecimal() == 0.0012m
                && jsonOk.Contains("你好，任务完成") // UnsafeRelaxedJsonEscaping：中文可读
                && docErr.RootElement.GetProperty("subtype").GetString() == "error"
                && docErr.RootElement.GetProperty("is_error").GetBoolean()
                && docErr.RootElement.GetProperty("result").GetString() == "网关不可用"
                && !docErr.RootElement.TryGetProperty("total_cost_usd", out _);

            Console.WriteLine($"  基础解析: {(okBasic ? "OK" : "FAIL")}");
            Console.WriteLine($"  选项取值: {(okValues ? "OK" : "FAIL")}");
            Console.WriteLine($"  帮助与错误: {(okMisc ? "OK" : "FAIL")}");
            Console.WriteLine($"  配置覆盖: {(okApply ? "OK" : "FAIL")}");
            Console.WriteLine($"  JSON 结果: {(okJson ? "OK" : "FAIL")}");

            var okCli = okBasic && okValues && okMisc && okApply && okJson;
            Console.WriteLine($"  【测试 3.47】{(okCli ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.48 代码检查点（FileChangeJournal 落盘 + /rewind code）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.48】代码检查点（跨进程回退代码）");

            var cpRoot = Path.Combine(Path.GetTempPath(), "skagent-ckpt-" + Guid.NewGuid().ToString("N")[..8]);
            var workDir = Path.Combine(cpRoot, "work");
            var storeRoot = Path.Combine(cpRoot, "ckpt");
            Directory.CreateDirectory(workDir);

            var journal = new FileChangeJournal();
            var store = new CheckpointStore(storeRoot);
            journal.AttachCheckpoints(store);

            // 模拟文件工具的一次改动：写入前取原字节，写入后记录（与 FileSystemPlugin 同序）
            string ApplyChange(FileChangeJournal j, string name, string? content)
            {
                var full = Path.Combine(workDir, name);
                var before = File.Exists(full) ? File.ReadAllBytes(full) : null;
                if (content is null)
                    File.Delete(full);
                else
                    File.WriteAllText(full, content);
                j.Record(content is null ? "删除文件" : "写入文件", full, name, before is not null, before);
                return full;
            }

            // ① 结构与轮次：两轮改动、blob 按内容寻址、轮次号跨实例恢复
            var t1 = journal.StartTurn();
            ApplyChange(journal, "a.txt", "v1");
            ApplyChange(journal, "b.txt", "b1");
            var t2 = journal.StartTurn();
            ApplyChange(journal, "a.txt", "v2");
            ApplyChange(journal, "c.txt", "c1");

            var turnsAfter = store.ListTurns();
            var blobCount = Directory.Exists(Path.Combine(storeRoot, CheckpointStore.BlobsDirName))
                ? Directory.GetFiles(Path.Combine(storeRoot, CheckpointStore.BlobsDirName)).Length
                : 0;
            var reloaded = new CheckpointStore(storeRoot);
            var okStructure = t1 == 1 && t2 == 2
                && journal.CurrentTurn == 2
                && store.CurrentTurn == 2
                && reloaded.CurrentTurn == 2    // 新实例从 journal.jsonl 恢复轮次号
                && turnsAfter.Count == 2
                && turnsAfter[0] is { Turn: 1, Changes: 2 }
                && turnsAfter[1] is { Turn: 2, Changes: 2 }
                && blobCount == 1               // 只有 a.txt 的「改动前」v1 需要保存（新建文件没有 before）
                && File.Exists(Path.Combine(storeRoot, CheckpointStore.JournalFileName));

            // ② 回退最近一轮：a.txt 回到 v1、删掉本轮新建的 c.txt，上一轮的 b.txt 不动
            var back1 = store.RewindCode(1);
            var okRewind = back1.Restored == 2
                && back1.TargetTurn == 1
                && File.ReadAllText(Path.Combine(workDir, "a.txt")) == "v1"
                && !File.Exists(Path.Combine(workDir, "c.txt"))
                && File.Exists(Path.Combine(workDir, "b.txt"));

            // ③ 外部改动保护：Agent 改完后文件又被别人改过 → 默认跳过，--force 才覆盖
            var t3 = journal.StartTurn();
            var bPath = ApplyChange(journal, "b.txt", "b-agent");
            File.WriteAllText(bPath, "b-user"); // 外部改动（Agent 不知道）
            var guarded = store.RewindCode(1);
            var guardedSkipped = guarded.Restored == 0
                && guarded.Details.Any(d => d.Contains("又被修改过"))
                && File.ReadAllText(bPath) == "b-user";
            var forced = store.RewindCode(1, force: true);
            var okExternal = guardedSkipped && t3 == 3
                && forced.Restored == 1
                && File.ReadAllText(bPath) == "b1";

            // ④ 重启后继续记轮次；回退会删除本轮新建的文件
            var journal2 = new FileChangeJournal();
            var store2 = new CheckpointStore(storeRoot);
            journal2.AttachCheckpoints(store2);
            var t4 = journal2.StartTurn();
            ApplyChange(journal2, "d.txt", "d1");
            var backNew = store2.RewindCode(1);
            var okRestart = t4 == 4
                && journal2.CurrentTurn == 4
                && backNew.Restored == 1
                && !File.Exists(Path.Combine(workDir, "d.txt"));

            // ⑤ /rewind 参数解析：模式 / 轮次夹取 / --force / 错误
            var pDefault = AgentService.ParseRewindCommand("/rewind");
            var pNum = AgentService.ParseRewindCommand("/rewind 3");
            var pCode = AgentService.ParseRewindCommand("/rewind code");
            var pCodeNum = AgentService.ParseRewindCommand("/rewind --code 2");
            var pCodeEq = AgentService.ParseRewindCommand("/rewind --code=3");
            var pBoth = AgentService.ParseRewindCommand("/rewind both 2 --force");
            var pList = AgentService.ParseRewindCommand("/rewind list");
            var pListFlag = AgentService.ParseRewindCommand("/rewind --list");
            var pBad = AgentService.ParseRewindCommand("/rewind 乱写");
            var pClamp = AgentService.ParseRewindCommand("/rewind code 9999");
            var okParse = pDefault is { Conversation: true, Code: false, Turns: 1, Force: false, Error: null }
                && pNum is { Conversation: true, Turns: 3 }
                && pCode is { Conversation: false, Code: true, Turns: 1 }
                && pCodeNum is { Code: true, Turns: 2 }
                && pCodeEq is { Code: true, Turns: 3 }
                && pBoth is { Code: true, Conversation: true, Turns: 2, Force: true }
                && pList.List && pListFlag.List
                && pBad.Error is not null && pBad.Error.Contains("无法识别")
                && pClamp.Turns == 500;

            // ⑥ 未接入检查点的日志：StartTurn 安全返回 0，不影响普通 /undo
            var plainJournal = new FileChangeJournal();
            var plainTurn = plainJournal.StartTurn();
            var okPlain = plainTurn == 0 && plainJournal.CurrentTurn == 0 && plainJournal.Checkpoints is null;

            try { Directory.Delete(cpRoot, recursive: true); } catch { }

            Console.WriteLine($"  轮次与快照: {(okStructure ? "OK" : "FAIL")}");
            Console.WriteLine($"  回退最近一轮: {(okRewind ? "OK" : "FAIL")}");
            Console.WriteLine($"  外部改动保护: {(okExternal ? "OK" : "FAIL")}");
            Console.WriteLine($"  重启后续记: {(okRestart ? "OK" : "FAIL")}");
            Console.WriteLine($"  参数解析: {(okParse ? "OK" : "FAIL")}");
            Console.WriteLine($"  未接入时降级: {(okPlain ? "OK" : "FAIL")}");

            var okCheckpoint = okStructure && okRewind && okExternal && okRestart && okParse && okPlain;
            Console.WriteLine($"  【测试 3.48】{(okCheckpoint ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.49 --continue 续接最近会话
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.49】-c/--continue 续接最近会话");

            // ① 参数解析：-c / --continue / 与 --resume 互斥 / 可与 -p 组合
            var cShort = CliOptions.Parse(["-c"]);
            var cLong = CliOptions.Parse(["--continue"]);
            var cPrint = CliOptions.Parse(["-p", "接着上次的任务继续", "-c"]);
            var cBoth = CliOptions.Parse(["-c", "--resume", "20260101-100000"]);
            var okParseContinue = cShort.ContinueLatest && cShort.Error is null && cShort.ResumeId is null
                && cLong.ContinueLatest
                && cPrint is { ContinueLatest: true, Mode: CliOptions.RunMode.Print, Prompt: "接着上次的任务继续" }
                && cBoth.Error is not null && cBoth.Error.Contains("只能选一个");

            // ② 最近会话解析：按创建时间倒序、缺失目录返回 null、只读不建文件
            var sessRoot = Path.Combine(Path.GetTempPath(), "skagent-cont-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(sessRoot);
            File.WriteAllText(Path.Combine(sessRoot, "20260101-100000.jsonl"),
                "{\"role\":\"user\",\"ts\":\"2026-01-01T10:00:00\",\"content\":\"旧会话\"}\n");
            File.WriteAllText(Path.Combine(sessRoot, "20260202-100000.jsonl"),
                "{\"role\":\"user\",\"ts\":\"2026-02-02T10:00:00\",\"content\":\"新会话\"}\n");
            var filesBefore = Directory.GetFiles(sessRoot).Length;

            var latest = SessionStore.FindLatestSessionId(sessRoot, includeCrossBuild: false);
            var latestCross = SessionStore.FindLatestSessionId(sessRoot); // 跨构建目录不会引入干扰
            var missing = SessionStore.FindLatestSessionId(Path.Combine(sessRoot, "no-such-dir"));
            var filesAfter = Directory.GetFiles(sessRoot).Length;

            var okResolve = latest == "20260202-100000"
                && latestCross == "20260202-100000"
                && missing is null
                && filesAfter == filesBefore; // 解析过程不新建会话文件

            // ③ 无历史文件（空目录）也返回 null，而不是抛异常
            var emptyRoot = Path.Combine(sessRoot, "empty");
            Directory.CreateDirectory(emptyRoot);
            var okEmpty = SessionStore.FindLatestSessionId(emptyRoot) is null;

            try { Directory.Delete(sessRoot, recursive: true); } catch { }

            Console.WriteLine($"  参数解析: {(okParseContinue ? "OK" : "FAIL")}");
            Console.WriteLine($"  最近会话解析: {(okResolve ? "OK" : "FAIL")}");
            Console.WriteLine($"  空会话目录: {(okEmpty ? "OK" : "FAIL")}");

            var okContinue = okParseContinue && okResolve && okEmpty;
            Console.WriteLine($"  【测试 3.49】{(okContinue ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.50 --version 版本信息
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.50】-v/--version 版本信息");

            // ① 参数解析：-v / --version 都能命中；与 -p 组合不误判；普通调用不触发
            var vShort = CliOptions.Parse(["-v"]);
            var vLong = CliOptions.Parse(["--version"]);
            var vExtra = CliOptions.Parse(["--version", "ignored"]);
            var vNormal = CliOptions.Parse(["-p", "只回复 OK"]);
            var vHelp = CliOptions.Parse(["--help"]);
            var okParseVersion = vShort is { ShowVersion: true, Error: null, Mode: CliOptions.RunMode.Interactive }
                && vLong.ShowVersion
                && vExtra is { ShowVersion: true, Error: null }   // --version 是终止型参数，多余位置参数不报错
                && !vNormal.ShowVersion && vNormal.Error is null
                && !vHelp.ShowVersion;

            // ② 版本文本：形如 0.7.0、不带 SDK 追加的 +commit 后缀
            var version = CliOptions.ShortVersion();
            var okVersionText = !string.IsNullOrWhiteSpace(version)
                && !version.Contains('+')
                && System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d+\.\d+(\.\d+)?([.\-+][0-9A-Za-z.\-]+)?$");

            // ③ 输出三行（版本 / 运行时 / 模型），配置为空时给出「未配置」
            var line = CliOptions.VersionLine("qwen3-coder-plus");
            var emptyLine = CliOptions.VersionLine(null);
            var okLine = line.Contains($"SKAgent {version}")
                && line.Contains("运行时: .NET")
                && line.Contains("模型: qwen3-coder-plus")
                && emptyLine.Contains("（未配置）")
                && line.Split('\n').Length == 3;

            Console.WriteLine($"  参数解析: {(okParseVersion ? "OK" : "FAIL")}");
            Console.WriteLine($"  版本文本: {(okVersionText ? "OK" : "FAIL")}");
            Console.WriteLine($"  输出格式: {(okLine ? "OK" : "FAIL")}");

            var okVersion = okParseVersion && okVersionText && okLine;
            Console.WriteLine($"  【测试 3.50】{(okVersion ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.51 --output-format stream-json（NDJSON 事件流）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.51】--output-format stream-json 事件流");

            // ① 格式解析：stream-json 合法、大小写归一、非法值提示里列出三种格式
            var sj = CliOptions.Parse(["-p", "列目录", "--output-format", "stream-json"]);
            var sjUpper = CliOptions.Parse(["-p", "列目录", "--output-format=STREAM-JSON"]);
            var sjBad = CliOptions.Parse(["-p", "列目录", "--output-format", "xml"]);
            var okFormat = sj is { Error: null, OutputFormat: "stream-json", Mode: CliOptions.RunMode.Print }
                && sjUpper is { Error: null, OutputFormat: "stream-json" }
                && sjBad.Error is { } bad && bad.Contains("stream-json");

            // ② 紧凑结果：stream-json 的最后一行要求单行 JSON
            var compact = CliOptions.FormatJson("完成", "20260101-000000", "m1",
                TokenUsage.Zero, null, isError: false, indented: false);
            var okCompact = !compact.Contains('\n')
                && compact.Contains("\"type\":\"result\"")
                && compact.Contains("完成");

            // ③ 事件序列：每条一行、可逐行解析；空增量被跳过；工具调用/结果/最终结果字段齐全
            var sw = new StringWriter();
            var w = new StreamJsonWriter(sw);
            w.Init("20260101-000000", "m1", "E:/work");
            w.TextDelta("你");
            w.TextDelta("");
            w.TextDelta(null);
            w.AssistantMessage("你好");
            var call = new FunctionCallContent("write_file", "FileSystemPlugin", "call_1",
                new ToolArguments { ["path"] = "a.txt" });
            w.ToolUse(call);
            w.ToolResult(call, "已写入 a.txt", false);
            w.ToolResult(call, "写入失败", true);
            w.Result("你好", "20260101-000000", "m1", TokenUsage.Zero, null, isError: false);

            var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.TrimEnd('\r')).ToArray();
            var docs = new List<JsonDocument>();
            var okLines = true;
            foreach (var l in lines)
            {
                try { docs.Add(JsonDocument.Parse(l)); }
                catch { okLines = false; }
            }

            var types = docs.Select(d => d.RootElement.GetProperty("type").GetString()).ToArray();
            var okSequence = okLines && types.SequenceEqual(
                ["system", "stream_event", "assistant", "assistant", "user", "user", "result"]);

            var toolUse = docs[3].RootElement.GetProperty("message").GetProperty("content")[0];
            var toolResult = docs[5].RootElement.GetProperty("message").GetProperty("content")[0];
            var okEvents = okSequence
                && docs[0].RootElement.GetProperty("subtype").GetString() == "init"
                && docs[0].RootElement.GetProperty("session_id").GetString() == "20260101-000000"
                && docs[1].RootElement.GetProperty("event").GetProperty("text").GetString() == "你"
                && toolUse.GetProperty("type").GetString() == "tool_use"
                && toolUse.GetProperty("id").GetString() == "call_1"
                && toolUse.GetProperty("name").GetString() == "write_file"
                && toolUse.GetProperty("input").GetProperty("path").GetString() == "a.txt"
                && toolResult.GetProperty("type").GetString() == "tool_result"
                && toolResult.GetProperty("tool_use_id").GetString() == "call_1"
                && toolResult.GetProperty("is_error").GetBoolean()
                && docs[^1].RootElement.GetProperty("type").GetString() == "result"
                && docs[^1].RootElement.GetProperty("result").GetString() == "你好";

            // 中文不转义，人也能直接读管道输出
            var okChinese = sw.ToString().Contains("你好") && sw.ToString().Contains("已写入 a.txt");

            foreach (var d in docs) d.Dispose();

            Console.WriteLine($"  格式解析: {(okFormat ? "OK" : "FAIL")}");
            Console.WriteLine($"  紧凑结果: {(okCompact ? "OK" : "FAIL")}");
            Console.WriteLine($"  事件序列: {(okEvents ? "OK" : "FAIL")}");
            Console.WriteLine($"  中文可读: {(okChinese ? "OK" : "FAIL")}");

            var okStreamJson = okFormat && okCompact && okEvents && okChinese;
            Console.WriteLine($"  【测试 3.51】{(okStreamJson ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.52 --append-system-prompt 追加系统提示
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.52】--append-system-prompt 追加系统提示");

            // ① 参数解析：独立取值 / 内联 / 首个位置后仍可识别 / 缺值报错
            var ap = CliOptions.Parse(["-p", "x", "--append-system-prompt", " 总是用中文回答 "]);
            var apInline = CliOptions.Parse(["-p", "x", "--append-system-prompt=回答末尾加【完】"]);
            var apMissing = CliOptions.Parse(["-p", "x", "--append-system-prompt"]);
            var apNone = CliOptions.Parse(["-p", "x"]);
            var okParseAppend = ap is { Error: null, AppendSystemPrompt: "总是用中文回答" }
                && apInline.AppendSystemPrompt == "回答末尾加【完】"
                && apMissing.Error is not null && apMissing.Error.Contains("缺少文本")
                && apNone.AppendSystemPrompt is null;

            // ② 配置覆盖：写 AppendSystemPrompt 且不替换 SystemPrompt（原提示保持不变）
            var s = new AgentSettings();
            var original = s.SystemPrompt;
            ap.Apply(s);
            var okApply = s.AppendSystemPrompt == "总是用中文回答" && s.SystemPrompt == original;

            // ③ 规范化：空白 → null；普通文本 trim；超长截断并带标记
            var longText = new string('字', 20);
            var okNormalize = AgentService.NormalizeAppendSystemPrompt("   ") is null
                && AgentService.NormalizeAppendSystemPrompt("  用中文  ") == "用中文"
                && AgentService.NormalizeAppendSystemPrompt(longText, maxChars: 10) is { } cut
                && cut.StartsWith(new string('字', 10)) && cut.Contains("已截断");

            Console.WriteLine($"  参数解析: {(okParseAppend ? "OK" : "FAIL")}");
            Console.WriteLine($"  配置覆盖: {(okApply ? "OK" : "FAIL")}");
            Console.WriteLine($"  规范化: {(okNormalize ? "OK" : "FAIL")}");

            var okAppend = okParseAppend && okApply && okNormalize;
            Console.WriteLine($"  【测试 3.52】{(okAppend ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.53 --add-dir 启动扩展可访问目录
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.53】--add-dir 启动扩展可访问目录");

            // ① 参数解析：可重复、保持顺序、支持内联、去引号、缺值报错
            var dirs = CliOptions.Parse(["-p", "x", "--add-dir", "logs", "--add-dir", "\"C:/Work/a b\"", "--add-dir=D:/d"]);
            var dirsMissing = CliOptions.Parse(["-p", "x", "--add-dir"]);
            var dirsNone = CliOptions.Parse(["-p", "x"]);
            var okParseDirs = dirs.AddDirs is { Length: 3 }
                && dirs.AddDirs[0] == "logs"
                && dirs.AddDirs[1] == "C:/Work/a b"      // 引号被去掉，空格保留
                && dirs.AddDirs[2] == "D:/d"
                && dirsMissing.Error is not null && dirsMissing.Error.Contains("缺少目录")
                && dirsNone.AddDirs is null && dirsNone.Error is null;

            // ② 与 /add-dir 同一套校验：存在的目录可加、被覆盖（嵌套）/缺失的目录被拒
            // 额外目录必须是基础目录之外的兄弟目录（基础目录的子目录本来就在访问范围内）
            var tag = Guid.NewGuid().ToString("N")[..8];
            var dirRoot = Path.Combine(Path.GetTempPath(), "skagent-base-" + tag);
            var extra = Path.Combine(Path.GetTempPath(), "skagent-extra-" + tag);
            var nested = Path.Combine(extra, "nested");
            Directory.CreateDirectory(dirRoot);
            Directory.CreateDirectory(nested);
            var plugin = new FileSystemPlugin(dirRoot);
            var addOk = plugin.AddRoot(extra);
            var addNested = plugin.AddRoot(nested);     // 已被额外目录覆盖
            var addMissing = plugin.AddRoot(Path.Combine(Path.GetTempPath(), "skagent-nope-" + tag));
            var okValidate = addOk.Success
                && !addNested.Success
                && !addMissing.Success
                && plugin.ExtraRoots.Count == 1;
            try { Directory.Delete(dirRoot, recursive: true); } catch { }
            try { Directory.Delete(extra, recursive: true); } catch { }

            Console.WriteLine($"  参数解析: {(okParseDirs ? "OK" : "FAIL")}");
            Console.WriteLine($"  目录校验: {(okValidate ? "OK" : "FAIL")}");

            var okAddDir = okParseDirs && okValidate;
            Console.WriteLine($"  【测试 3.53】{(okAddDir ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.54 --permission-mode 启动权限模式
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.54】--permission-mode 启动权限模式");

            // ① 参数解析：四个取值（大小写不敏感）+ 别名 + 危险开关 + 非法值
            var pDefault = CliOptions.Parse(["-p", "x", "--permission-mode", "default"]);
            var pPlan = CliOptions.Parse(["-p", "x", "--permission-mode", "PLAN"]);
            var pAccept = CliOptions.Parse(["-p", "x", "--permission-mode", "acceptEdits"]);
            var pAlias = CliOptions.Parse(["-p", "x", "--permission-mode=accept-edits"]);
            var pBypass = CliOptions.Parse(["-p", "x", "--permission-mode", "bypassPermissions"]);
            var pDanger = CliOptions.Parse(["-p", "x", "--dangerously-skip-permissions"]);
            var pBad = CliOptions.Parse(["-p", "x", "--permission-mode", "yolo"]);
            var pNone = CliOptions.Parse(["-p", "x"]);
            var okParsePerm = pDefault.Permission == CliOptions.PermissionMode.Default
                && pPlan.Permission == CliOptions.PermissionMode.Plan
                && pAccept.Permission == CliOptions.PermissionMode.AcceptEdits
                && pAlias.Permission == CliOptions.PermissionMode.AcceptEdits
                && pBypass.Permission == CliOptions.PermissionMode.BypassPermissions
                && pDanger.Permission == CliOptions.PermissionMode.BypassPermissions
                && pBad.Error is not null && pBad.Error.Contains("acceptEdits")
                && pNone.Permission is null && pNone.Error is null;

            // ② 配置映射：acceptEdits → auto；plan → ask；bypass → auto + 关询问 + 清空工具限制
            var sAccept = new AgentSettings { ApprovalMode = "deny", PathAccessMode = "deny" };
            pAccept.Apply(sAccept);
            var sPlan = new AgentSettings { ApprovalMode = "auto", PathAccessMode = "ask" };
            pPlan.Apply(sPlan);
            var sBypass = new AgentSettings
            {
                ApprovalMode = "deny",
                ApproveFileChanges = true,
                ReadOnlyMode = true,
                PathAccessMode = "ask",
                AllowedTools = ["read_file"],
                DeniedTools = ["run_command"],
            };
            pBypass.Apply(sBypass);
            var okApplyPerm = sAccept.ApprovalMode == "auto"
                && sPlan.ApprovalMode == "ask"
                && sBypass is { ApprovalMode: "auto", ApproveFileChanges: false, ReadOnlyMode: false }
                && sBypass.AllowedTools.Length == 0 && sBypass.DeniedTools.Length == 0
                // 目录边界也随旁路放行；acceptEdits / plan 不得顺带扩大边界
                && sBypass.PathAccessMode == "auto"
                && sAccept.PathAccessMode == "deny"
                && sPlan.PathAccessMode == "ask";

            // ③ 策略生效：plan 拦写放读；bypass 得到的策略不限制任何工具
            var planPolicy = new ToolPolicy { PlanMode = true };
            var bypassPolicy = new ToolPolicy(sBypass.AllowedTools, sBypass.DeniedTools, sBypass.ReadOnlyMode);
            var okPolicy = !planPolicy.IsAllowed("write_file", out _)
                && planPolicy.IsAllowed("read_file", out _)
                && !bypassPolicy.IsRestricted
                && bypassPolicy.IsAllowed("write_file", out _)
                && bypassPolicy.IsAllowed("run_command", out _);

            Console.WriteLine($"  参数解析: {(okParsePerm ? "OK" : "FAIL")}");
            Console.WriteLine($"  配置映射: {(okApplyPerm ? "OK" : "FAIL")}");
            Console.WriteLine($"  策略生效: {(okPolicy ? "OK" : "FAIL")}");

            var okPerm = okParsePerm && okApplyPerm && okPolicy;
            Console.WriteLine($"  【测试 3.54】{(okPerm ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.55 /vim 输入模式（普通 / 插入）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.55】/vim 输入模式（普通 / 插入）");

            static ConsoleKeyInfo Key(ConsoleKey k, char c) => new(c, k, false, false, false);
            var esc = Key(ConsoleKey.Escape, '\x1b');

            // ① 开关与参数解析：默认关闭；toggle 后进插入态；on/off 与非法值
            var vim = new VimInputMode();
            var okParse = !vim.Enabled && vim.ModeLabel == ""
                && vim.Toggle() && vim.Enabled && vim.Current == VimInputMode.Mode.Insert && vim.ModeLabel == "I"
                && !vim.SetEnabled(false) && !vim.Enabled
                && AgentService.ParseVimModeArgument("", false) == true
                && AgentService.ParseVimModeArgument("on", false) == true
                && AgentService.ParseVimModeArgument("OFF", true) == false
                && AgentService.ParseVimModeArgument("bogus", true) is null;

            // ② 普通模式移动与编辑：Esc 回普通、h/l、w/b、0/$、x、i
            var buf = new InputBuffer();
            buf.InsertAtCursor("hello world");
            buf.MoveCursorTo(0);
            vim.SetEnabled(true);
            var escResult = vim.HandleKey(buf, esc, false, out var hEsc);   // 插入 → 普通
            var okNormal = escResult is null && hEsc && vim.ModeLabel == "N"
                && vim.HandleKey(buf, Key(ConsoleKey.H, 'h'), false, out var hH) is null && hH && buf.Cursor == 0
                && vim.HandleKey(buf, Key(ConsoleKey.L, 'l'), false, out _) is null && buf.Cursor == 1
                && vim.HandleKey(buf, Key(ConsoleKey.X, 'x'), false, out _) is null
                && buf.Input == "hllo world" && buf.Cursor == 1
                && vim.HandleKey(buf, Key(ConsoleKey.W, 'w'), false, out _) is null && buf.Cursor == 5
                && vim.HandleKey(buf, Key(ConsoleKey.B, 'b'), false, out _) is null && buf.Cursor == 0
                && vim.HandleKey(buf, Key(ConsoleKey.D0, '$'), false, out _) is null && buf.Cursor == 9
                && vim.HandleKey(buf, Key(ConsoleKey.D0, '0'), false, out _) is null && buf.Cursor == 0
                // 普通模式下未识别的可打印键不插入文本
                && vim.HandleKey(buf, Key(ConsoleKey.Z, 'z'), false, out var hZ) is null && hZ
                && buf.Input == "hllo world"
                // i 进入插入态，后续普通字符交回 InputBuffer（handled=false）
                && vim.HandleKey(buf, Key(ConsoleKey.I, 'i'), false, out var hI) is null && hI
                && vim.Current == VimInputMode.Mode.Insert
                && vim.HandleKey(buf, Key(ConsoleKey.A, 'A'), false, out var hIns) is null && !hIns;

            // ③ 多行 j/k 与普通模式 Enter 提交
            var multi = new InputBuffer();
            multi.InsertAtCursor("ab\ncde");
            multi.MoveCursorTo(0);
            var vim2 = new VimInputMode();
            vim2.SetEnabled(true);
            var _multiEsc = vim2.HandleKey(multi, esc, false, out _);       // 插入 → 普通（光标已在 0）
            var okMulti = vim2.HandleKey(multi, Key(ConsoleKey.J, 'j'), false, out _) is null && multi.Cursor == 3
                && vim2.HandleKey(multi, Key(ConsoleKey.L, 'l'), false, out _) is null && multi.Cursor == 4
                && vim2.HandleKey(multi, Key(ConsoleKey.K, 'k'), false, out _) is null && multi.Cursor == 1
                && vim2.HandleKey(multi, Key(ConsoleKey.D0, '$'), false, out _) is null && multi.Cursor == 1;

            var submitBuf = new InputBuffer();
            submitBuf.InsertAtCursor("task");
            var vim3 = new VimInputMode();
            vim3.SetEnabled(true);
            var _submitEsc = vim3.HandleKey(submitBuf, esc, false, out _);
            var submitted = vim3.HandleKey(submitBuf, Key(ConsoleKey.Enter, '\r'), false, out var hEnter);
            var okSubmit = hEnter && submitted == "task" && submitBuf.Input == "";

            // ④ 未启用时完全不接管；插入模式下普通字符交回 InputBuffer
            var off = new VimInputMode();
            var buf2 = new InputBuffer();
            var offSubmit = off.HandleKey(buf2, Key(ConsoleKey.A, 'a'), false, out var hOff);
            var okOff = offSubmit is null && !hOff;

            var insertVim = new VimInputMode();
            insertVim.SetEnabled(true);
            var buf3 = new InputBuffer();
            var insertKey = insertVim.HandleKey(buf3, Key(ConsoleKey.A, 'a'), false, out var hPassthrough);
            buf3.FeedKey(Key(ConsoleKey.A, 'a'), false);
            var okInsert = insertKey is null && !hPassthrough && buf3.Input == "a";

            // ⑤ 命令候选清单包含 /vim
            var okCommand = InputBuffer.CommandDefinitions.Any(c => c.Command == "/vim");

            Console.WriteLine($"  模式切换: {(okParse ? "OK" : "FAIL")}");
            Console.WriteLine($"  普通模式: {(okNormal ? "OK" : "FAIL")}");
            Console.WriteLine($"  多行与提交: {(okMulti && okSubmit ? "OK" : "FAIL")}");
            Console.WriteLine($"  插入态透传: {(okOff && okInsert ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令候选: {(okCommand ? "OK" : "FAIL")}");

            var okVim = okParse && okNormal && okMulti && okSubmit && okOff && okInsert && okCommand;
            Console.WriteLine($"  【测试 3.55】{(okVim ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.56 /terminal-setup 终端键位配置
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.56】/terminal-setup 终端键位配置");

            // ① 终端识别：WT_SESSION 优先 → ConEmu → TERM_PROGRAM → Windows 兜底 → 通用
            var detectOk = TerminalSetup.Detect(true, "wt-guid", "1234", "vscode", "xterm") == TerminalKind.WindowsTerminal
                && TerminalSetup.Detect(true, null, "1234", "vscode", "xterm") == TerminalKind.ConEmu
                && TerminalSetup.Detect(true, null, null, "vscode", "xterm") == TerminalKind.VsCode
                && TerminalSetup.Detect(false, null, null, "iTerm.app", "xterm-256color") == TerminalKind.Iterm2
                && TerminalSetup.Detect(false, null, null, "Apple_Terminal", "xterm-256color") == TerminalKind.AppleTerminal
                && TerminalSetup.Detect(true, null, null, null, null) == TerminalKind.WindowsConsole
                && TerminalSetup.Detect(false, null, null, null, "xterm-256color") == TerminalKind.Generic;

            // ② 开箱支持判定：Windows Terminal / ConEmu 可用，其余需要配置
            var supportOk = TerminalSetup.ShiftEnterWorksOutOfBox(TerminalKind.WindowsTerminal)
                && TerminalSetup.ShiftEnterWorksOutOfBox(TerminalKind.ConEmu)
                && !TerminalSetup.ShiftEnterWorksOutOfBox(TerminalKind.VsCode)
                && !TerminalSetup.ShiftEnterWorksOutOfBox(TerminalKind.Iterm2)
                && !TerminalSetup.ShiftEnterWorksOutOfBox(TerminalKind.Generic);

            // ③ 指引文本：包含终端名、发送键说明与对应终端的配置要点
            var wtReport = TerminalSetup.BuildReport(TerminalKind.WindowsTerminal);
            var codeReport = TerminalSetup.BuildReport(TerminalKind.VsCode);
            var consoleReport = TerminalSetup.BuildReport(TerminalKind.WindowsConsole);
            var reportOk = wtReport.Contains("Windows Terminal")
                && wtReport.Contains("无需额外配置")
                && wtReport.Contains("Enter（vim 普通模式同样是 Enter 发送）")
                && wtReport.Contains("不会修改你的终端配置")
                && codeReport.Contains("keybindings.json")
                && codeReport.Contains("workbench.action.terminal.sendSequence")
                && consoleReport.Contains("Alt+Enter");

            // ④ 命令候选清单包含 /terminal-setup
            var commandOk = InputBuffer.CommandDefinitions.Any(c => c.Command == "/terminal-setup");

            Console.WriteLine($"  终端识别: {(detectOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  开箱支持: {(supportOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  指引文本: {(reportOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令候选: {(commandOk ? "OK" : "FAIL")}");

            var okTerminal = detectOk && supportOk && reportOk && commandOk;
            Console.WriteLine($"  【测试 3.56】{(okTerminal ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.57 Ctrl+R 反向搜索输入历史
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.57】Ctrl+R 反向搜索输入历史");

            var entries = new[] { "git status", "dotnet build", "git commit" };

            // ① 开始搜索：保存草稿、从最新一条起、空查询命中最新；空历史拒绝开始
            var searcher = new HistorySearch();
            var openOk = searcher.Open(entries, "draft")
                && searcher.Active
                && searcher.Query == ""
                && searcher.Match == "git commit"
                && searcher.Position == 0;
            var emptySearcher = new HistorySearch();
            openOk = openOk && !emptySearcher.Open(Array.Empty<string>(), "x") && !emptySearcher.Active;

            // ② 查询变化后从最新重算；无匹配时 Match 为 null，回退查询可恢复命中
            foreach (var ch in "git ") searcher.AppendChar(ch);
            var q1 = searcher.Query == "git " && searcher.Match == "git commit";
            searcher.AppendChar('s'); // "git s" → 只有 "git status"
            var q2 = searcher.Match == "git status" && searcher.Position == 2;
            searcher.Backspace(); // 回到 "git "
            var q3 = searcher.Query == "git " && searcher.Match == "git commit";
            searcher.AppendChar('x'); // "git x" → 无匹配
            var q4 = searcher.Match is null && searcher.Position == -1;
            searcher.Backspace();
            var q5 = searcher.Match == "git commit";
            var queryOk = q1 && q2 && q3 && q4 && q5;

            // ③ 命中之间移动：Next 向更旧、Previous 向更新，到头保持不动
            var mover = new HistorySearch();
            mover.Open(new[] { "alpha", "beta", "gamma beta" }, "");
            var m1 = mover.Match == "gamma beta" && mover.Position == 0;
            mover.AppendChar('b'); // 新→旧：gamma beta(0)、beta(1)
            var m2 = mover.Match == "gamma beta";
            mover.Next();
            var m3 = mover.Match == "beta" && mover.Position == 1;
            mover.Next(); // alpha 不含 b → 保持 "beta"
            var m4 = mover.Match == "beta" && mover.Position == 1;
            mover.Previous();
            var m5 = mover.Match == "gamma beta" && mover.Position == 0;
            mover.Previous(); // 已是最新 → 保持
            var m6 = mover.Match == "gamma beta" && mover.Position == 0;
            var moveOk = m1 && m2 && m3 && m4 && m5 && m6;

            // ④ 接受返回命中并清空状态；取消恢复草稿
            var acceptSearcher = new HistorySearch();
            acceptSearcher.Open(entries, "draft");
            acceptSearcher.AppendChar('b'); // 只有 "dotnet build" 含 b
            var accepted = acceptSearcher.Accept();
            var acceptOk = accepted == "dotnet build"
                && !acceptSearcher.Active
                && acceptSearcher.Match is null
                && acceptSearcher.Query == "";
            var cancelSearcher = new HistorySearch();
            cancelSearcher.Open(entries, "my draft");
            cancelSearcher.AppendChar('d');
            var cancelOk = cancelSearcher.Cancel() == "my draft" && !cancelSearcher.Active;

            // ⑤ 大小写不敏感；多行条目参与匹配；纯函数判定
            var ci = new HistorySearch();
            ci.Open(new[] { "README.md", "line1\nLine2" }, "");
            ci.AppendChar('r');
            var c1 = ci.Match == "README.md";
            ci.AppendChar('e');
            var c2 = ci.Match == "README.md";
            ci.Backspace();
            ci.Backspace();       // 查询清空 → 命中最新（多行条目）
            ci.AppendChar('l');
            var c3 = ci.Match == "line1\nLine2";
            var ciOk = c1 && c2 && c3
                && HistorySearch.Matches("GIT Status", "git s")
                && !HistorySearch.Matches("abc", "xyz");

            Console.WriteLine($"  开始搜索: {(openOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  查询重算: {(queryOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  命中移动: {(moveOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  接受取消: {(acceptOk && cancelOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  忽略大小写: {(ciOk ? "OK" : "FAIL")}");

            var okSearch = openOk && queryOk && moveOk && acceptOk && cancelOk && ciOk;
            Console.WriteLine($"  【测试 3.57】{(okSearch ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.58 --disallowed-tools 工具黑名单
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.58】--disallowed-tools 工具黑名单");

            // ① 解析：逗号/空格混排，可重复出现累加
            var d1 = CliOptions.Parse(["-p", "x", "--disallowed-tools", "run_command, write_file delete_file"]);
            var d2 = CliOptions.Parse(["-p", "x", "--disallowed-tools", "run_command",
                "--disallowed-tools=web_post"]);
            var parseOk = d1.Error is null
                && d1.DeniedTools is { Length: 3 }
                && d1.DeniedTools.Contains("run_command")
                && d1.DeniedTools.Contains("write_file")
                && d1.DeniedTools.Contains("delete_file")
                && d2.Error is null
                && d2.DeniedTools is { Length: 2 }
                && d2.DeniedTools.Contains("web_post")
                && d2.AllowedTools is null;

            // ② 缺值报错
            var missing = CliOptions.Parse(["-p", "x", "--disallowed-tools"]);
            var missingOk = missing.Error is not null && missing.Error.Contains("--disallowed-tools");

            // ③ 应用到配置：覆盖配置文件里的黑名单，且不动白名单
            var settings = new AgentSettings { DeniedTools = ["old_tool"], AllowedTools = ["read_file"] };
            CliOptions.Parse(["-p", "x", "--disallowed-tools", "run_command"]).Apply(settings);
            var applyOk = settings.DeniedTools.Length == 1
                && settings.DeniedTools[0] == "run_command"
                && settings.AllowedTools.Length == 1
                && settings.AllowedTools[0] == "read_file";

            // ④ 策略生效：只禁黑名单内工具，其余照常；黑名单优先于白名单（同名同时出现也拒绝）
            var policy = new ToolPolicy(null, ["run_command"], readOnlyMode: false);
            var blocked = policy.IsAllowed("CommandPlugin.run_command", out var denial1);
            var otherAllowed = policy.IsAllowed("read_file", out _);
            var both = new ToolPolicy(["run_command"], ["run_command"], readOnlyMode: false);
            var denyWins = !both.IsAllowed("run_command", out var denial2)
                && !string.IsNullOrWhiteSpace(denial2);
            var policyOk = !blocked && !string.IsNullOrWhiteSpace(denial1) && otherAllowed && denyWins;

            Console.WriteLine($"  参数解析: {(parseOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  缺值报错: {(missingOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  写入配置: {(applyOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  策略生效: {(policyOk ? "OK" : "FAIL")}");

            var okDenied = parseOk && missingOk && applyOk && policyOk;
            Console.WriteLine($"  【测试 3.58】{(okDenied ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.59 --system-prompt 整体替换核心系统提示
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.59】--system-prompt 替换系统提示");

            // ① 解析：普通形式与内联形式；缺值报错
            var sp = CliOptions.Parse(["-p", "x", "--system-prompt", "你是审计助手"]);
            var spInline = CliOptions.Parse(["-p", "x", "--system-prompt=只回答 JSON"]);
            var spMissing = CliOptions.Parse(["-p", "x", "--system-prompt"]);
            var parseOk = sp is { Error: null, SystemPrompt: "你是审计助手", AppendSystemPrompt: null }
                && spInline is { Error: null, SystemPrompt: "只回答 JSON" }
                && spMissing.Error is not null && spMissing.Error.Contains("--system-prompt");

            // ② 互斥：同时给替换与追加 → 参数错误（提示两者互斥）
            var conflict = CliOptions.Parse(["-p", "x", "--system-prompt", "A", "--append-system-prompt", "B"]);
            var conflictOk = conflict.Error is not null
                && conflict.Error.Contains("--system-prompt")
                && conflict.Error.Contains("--append-system-prompt");

            // ③ 应用：整体替换 systemPrompt，不动 appendSystemPrompt（未给时）
            var settings = new AgentSettings
            {
                SystemPrompt = "原有核心提示",
                AppendSystemPrompt = "原有附加指令",
            };
            CliOptions.Parse(["-p", "x", "--system-prompt", "新的核心提示"]).Apply(settings);
            var applyOk = settings.SystemPrompt == "新的核心提示"
                && settings.AppendSystemPrompt == "原有附加指令";

            // ④ 「替换」不影响后续分节的拼接入口：只换核心提示，其它分节仍由 BuildSystemPromptSections 追加
            var sectionsOk = settings.SystemPrompt.Contains("新的核心提示");

            Console.WriteLine($"  参数解析: {(parseOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  互斥校验: {(conflictOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  写入配置: {(applyOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  核心分节: {(sectionsOk ? "OK" : "FAIL")}");

            var okSystemPrompt = parseOk && conflictOk && applyOk && sectionsOk;
            Console.WriteLine($"  【测试 3.59】{(okSystemPrompt ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.60 --settings 外部设置层（优先级高于 .claude 两层，低于命令行覆盖）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.60】--settings 外部设置层");

            var dir = Path.Combine(Path.GetTempPath(), "skagent-e2e-settings-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            var goodPath = Path.Combine(dir, "team.json");
            File.WriteAllText(goodPath, """{ "Model": "team-model", "MaxToolSteps": 7 }""");
            var badPath = Path.Combine(dir, "bad.json");
            File.WriteAllText(badPath, "{ 这不是 JSON ");
            var arrayPath = Path.Combine(dir, "array.json");
            File.WriteAllText(arrayPath, "[1,2,3]");
            var missingPath = Path.Combine(dir, "missing.json");

            // ① 解析：普通/内联形式；缺值与文件不存在都报参数错误
            var s1 = CliOptions.Parse(["-p", "x", "--settings", goodPath]);
            var s2 = CliOptions.Parse(["-p", "x", "--settings=" + goodPath]);
            var s3 = CliOptions.Parse(["-p", "x", "--settings"]);
            var s4 = CliOptions.Parse(["-p", "x", "--settings", missingPath]);
            var parseOk = s1 is { Error: null, SettingsFile: not null } && s1.SettingsFile == goodPath
                && s2 is { Error: null } && s2.SettingsFile == goodPath
                && s3.Error is not null && s3.Error.Contains("--settings")
                && s4.Error is not null && s4.Error.Contains("不存在");

            // ② 损坏 JSON / 顶层不是对象：同样报参数错误（而不是启动中途失败）
            var s5 = CliOptions.Parse(["-p", "x", "--settings", badPath]);
            var s6 = CliOptions.Parse(["-p", "x", "--settings", arrayPath]);
            var validateOk = s5.Error is not null && s5.Error.Contains("JSON")
                && s6.Error is not null && s6.Error.Contains("JSON 对象");

            // ③ 层序：.claude 项目层 → --settings 层 → 命令行覆盖（后者最高）
            var settings = new AgentSettings { Model = "base-model", MaxToolSteps = 3 };
            var projectLayer = SettingsLayers.ApplyJson(
                settings, "settings.json", """{ "Model": "project-model", "MaxToolSteps": 5 }""");
            var extraLayer = SettingsLayers.ApplyFile(settings, goodPath);
            var afterLayers = settings.Model;
            CliOptions.Parse(["-p", "x", "--model", "cli-model"]).Apply(settings);
            var layerOk = projectLayer.Error is null && extraLayer is { Error: null, Changed: true }
                && afterLayers == "team-model"
                && settings.Model == "cli-model"
                && settings.MaxToolSteps == 7;

            Console.WriteLine($"  参数解析: {(parseOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  文件校验: {(validateOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  层序优先: {(layerOk ? "OK" : "FAIL")}");

            try { Directory.Delete(dir, true); } catch { }

            var okSettings = parseOk && validateOk && layerOk;
            Console.WriteLine($"  【测试 3.60】{(okSettings ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.61 /bashes 后台命令清单（解析 / 渲染 / 与 list_commands 同口径）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.61】/bashes 后台命令清单");

            // ① 解析：list / stop <PID> / stop all / read <PID> [行数]，非法输入报错
            var l1 = BashesCommand.Parse("", out var e1);
            var l2 = BashesCommand.Parse("list", out var e2);
            var stop = BashesCommand.Parse("stop 4321", out var e3);
            var stopAll = BashesCommand.Parse("stop ALL", out var e4);
            var stopBad = BashesCommand.Parse("stop", out var e5);
            var stopBad2 = BashesCommand.Parse("stop abc", out var e6);
            var read = BashesCommand.Parse("read 77 50", out var e7);
            var readClamp = BashesCommand.Parse("read 77 9999", out var e8);
            var readBad = BashesCommand.Parse("read", out var e9);
            var unknown = BashesCommand.Parse("kill 1", out var e10);
            var parseOk = l1.Action == BashesCommand.Action.List && e1 is null
                && l2.Action == BashesCommand.Action.List && e2 is null
                && stop is { Action: BashesCommand.Action.Stop, Pid: 4321 } && e3 is null
                && stopAll.Action == BashesCommand.Action.StopAll && e4 is null
                && e5 is not null && e6 is not null
                && read is { Action: BashesCommand.Action.Read, Pid: 77, Lines: 50 } && e7 is null
                && readClamp.Lines == 500 && e8 is null
                && e9 is not null && e10 is not null
                && unknown.Action == BashesCommand.Action.List;

            // ② 空清单
            var emptyOk = BashesCommand.Format([]) == "~ 当前没有后台命令。";

            // ③ 渲染：PID / 运行状态 / 退出码 / 命令 / 日志 / 操作提示（与 list_commands 同口径）
            var at = new DateTime(2026, 1, 2, 3, 4, 5);
            List<BackgroundCommandRegistry.Snapshot> snapshots =
            [
                new(100, "dotnet run", @"C:\logs\a.log", at, true, null),
                new(200, "echo hi", @"C:\logs\b.log", at.AddMinutes(1), false, 0),
            ];
            var text = BashesCommand.Format(snapshots);
            var formatOk = text.Contains("后台命令 2 个")
                && text.Contains("PID 100 [运行中]")
                && text.Contains("PID 200 [已退出（退出码 0）]")
                && text.Contains(@"C:\logs\a.log")
                && text.Contains("/bashes stop <PID>")
                && text.Contains("echo hi");

            Console.WriteLine($"  参数解析: {(parseOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  空清单渲染: {(emptyOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  清单渲染: {(formatOk ? "OK" : "FAIL")}");

            var okBashes = parseOk && emptyOk && formatOk;
            Console.WriteLine($"  【测试 3.61】{(okBashes ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.62 Jupyter 笔记本编辑（NotebookEditor + notebook_* 工具）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.62】Jupyter 笔记本编辑");

            var nbJson = """
            {
             "cells": [
              {
               "cell_type": "markdown",
               "metadata": {},
               "source": [
                "# 标题\n",
                "说明文字"
               ]
              },
              {
               "cell_type": "code",
               "execution_count": 3,
               "id": "abc12345",
               "metadata": {},
               "outputs": [
                {
                 "name": "stdout",
                 "output_type": "stream",
                 "text": [
                  "42\n"
                 ]
                }
               ],
               "source": "print(42)"
              }
             ],
             "metadata": {
              "kernelspec": {
               "display_name": "Python 3",
               "name": "python3"
              },
              "note": "中文说明"
             },
             "nbformat": 4,
             "nbformat_minor": 5
            }

            """;

            // 源码文件的换行风格不应影响断言：统一成 LF（另用 crlfJson 单独验证 CRLF 保真）
            nbJson = nbJson.Replace("\r\n", "\n");

            // ① 读取：清单 / 单格 / 源码两种写法（数组 / 字符串）
            var notebook = NotebookEditor.TryLoad(nbJson, out var loadError);
            var cells = notebook is null ? [] : NotebookEditor.Cells(notebook);
            var overview = notebook is null ? "" : NotebookEditor.FormatOverview(notebook, "demo.ipynb");
            var cell0 = notebook is null ? "" : NotebookEditor.FormatCell(notebook, 0);
            var loadOk = notebook is not null && loadError is null
                && cells.Count == 2
                && cells[0] is { CellType: "markdown", SourceIsArray: true, Source: "# 标题\n说明文字", LineCount: 2 }
                && cells[1] is { CellType: "code", SourceIsArray: false, Source: "print(42)" }
                && overview.Contains("#0 [markdown] 2 行")
                && overview.Contains("#1 [code] 1 行")
                && cell0.Contains("# 标题");

            // ② 替换：code 源码变了 → 清空旧输出 / execution_count；id、metadata 保留；数组写法保持数组
            var replaceOk = notebook is not null
                && NotebookEditor.TryReplace(notebook, 1, "print(43)", null, out var replaceError)
                && replaceError is null
                && NotebookEditor.TryReplace(notebook, 0, "# 新标题\n正文", null, out _);
            var codeCell = notebook?["cells"] is JsonArray c1 ? c1[1] as JsonObject : null;
            var mdCell = notebook?["cells"] is JsonArray c0 ? c0[0] as JsonObject : null;
            replaceOk = replaceOk
                && codeCell is not null
                && NotebookEditor.ReadSource(codeCell["source"]) == "print(43)"
                && codeCell.ContainsKey("execution_count") && codeCell["execution_count"] is null
                && codeCell["outputs"] is JsonArray { Count: 0 }
                && codeCell["id"]?.GetValue<string>() == "abc12345"
                && mdCell?["source"] is JsonArray { Count: 2 };

            // ③ 类型切换：code → markdown 去掉输出字段；markdown → code 补回；非法类型报错
            var typeOk = notebook is not null
                && NotebookEditor.TryReplace(notebook, 1, null, "markdown", out _)
                && codeCell is not null && !codeCell.ContainsKey("outputs") && !codeCell.ContainsKey("execution_count")
                && NotebookEditor.TryReplace(notebook, 0, null, "code", out _)
                && mdCell?["outputs"] is JsonArray { Count: 0 } && mdCell.ContainsKey("execution_count")
                && !NotebookEditor.TryReplace(notebook, 0, null, "sql", out var badType) && badType!.Contains("不支持");

            // ④ 插入 / 删除 / 越界
            var insertOk = notebook is not null
                && NotebookEditor.TryInsert(notebook, 2, "x = 1", "code", out _)
                && NotebookEditor.Cells(notebook) is var afterInsert && afterInsert.Count == 3
                && afterInsert[2] is { CellType: "code", Source: "x = 1" }
                && NotebookEditor.TryDelete(notebook, 0, out _)
                && NotebookEditor.Cells(notebook).Count == 2
                && !NotebookEditor.TryDelete(notebook, 99, out var rangeError) && rangeError!.Contains("超出范围")
                && !NotebookEditor.TryInsert(notebook, 99, "y", "code", out var insertRange) && insertRange!.Contains("超出范围");

            // ⑤ 序列化：保留 1 空格缩进 / 结尾换行 / 未知字段 / 中文不转义 / 换行风格跟随原文
            var serialized = notebook is null ? "" : NotebookEditor.Serialize(notebook, NotebookEditor.DetectIndent(nbJson), newline: NotebookEditor.DetectNewLine(nbJson));
            var crlfJson = nbJson.Replace("\n", "\r\n");
            var crlfNotebook = NotebookEditor.TryLoad(crlfJson, out _);
            var crlfSerialized = crlfNotebook is null
                ? ""
                : NotebookEditor.Serialize(crlfNotebook, NotebookEditor.DetectIndent(crlfJson), newline: NotebookEditor.DetectNewLine(crlfJson));
            var serializeOk = NotebookEditor.DetectIndent(nbJson) == 1
                && NotebookEditor.DetectNewLine(nbJson) == "\n"
                && NotebookEditor.DetectNewLine(crlfJson) == "\r\n"
                && serialized.StartsWith("{\n \"cells\"")
                && serialized.EndsWith("\n")
                && !serialized.Contains("\r\n")
                && crlfSerialized.StartsWith("{\r\n \"cells\"")
                && crlfSerialized.EndsWith("\r\n")
                && serialized.Contains("\"nbformat_minor\": 5")
                && serialized.Contains("中文说明")
                && !serialized.Contains("\\u4e2d");

            // ⑥ 插件层：真实文件上的读 / 改 / 插 / 删（确认门在非交互下自动放行）
            var nbDir = Path.Combine(Path.GetTempPath(), "skagent-e2e-nb-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(nbDir);
            var nbPath = Path.Combine(nbDir, "demo.ipynb");
            File.WriteAllText(nbPath, nbJson);
            var fsNb = new FileSystemPlugin(nbDir, approveChanges: false);

            var listText = fsNb.NotebookRead("demo.ipynb");
            var cellText = fsNb.NotebookRead("demo.ipynb", 1);
            var editText = fsNb.NotebookEdit("demo.ipynb", 1, "print(43)");
            var afterEdit = File.ReadAllText(nbPath);
            var insertText = fsNb.NotebookInsert("demo.ipynb", 2, "print('new')");
            var deleteText = fsNb.NotebookDelete("demo.ipynb", 0);
            var finalCells = NotebookEditor.TryLoad(File.ReadAllText(nbPath), out _) is { } finalNb
                ? NotebookEditor.Cells(finalNb)
                : [];
            var pluginOk = listText.Contains("#1 [code]")
                && cellText.Contains("print(42)")
                && editText.Contains("已更新")
                && afterEdit.Contains("print(43)")
                && insertText.Contains("插入单元格")
                && deleteText.Contains("已删除")
                && finalCells.Count == 2
                && finalCells[0].Source == "print(43)";
            try { Directory.Delete(nbDir, true); } catch { }

            Console.WriteLine($"  读取与清单: {(loadOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  替换与输出清理: {(replaceOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  类型切换: {(typeOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  插入删除: {(insertOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  序列化保真: {(serializeOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  工具落盘: {(pluginOk ? "OK" : "FAIL")}");

            var okNotebook = loadOk && replaceOk && typeOk && insertOk && serializeOk && pluginOk;
            Console.WriteLine($"  【测试 3.62】{(okNotebook ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.63 上下文分类明细（/context）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.63】上下文分类明细（/context）");

            // ① 条形图：空/有量/满格/宽度夹取
            var barOk = ContextReport.Bar(0, 100, 10) == new string('░', 10)
                && ContextReport.Bar(50, 100, 10).Count(ch => ch == '█') == 5
                && ContextReport.Bar(1, 1_000_000, 10).StartsWith('█')   // 极小占比至少给 1 格
                && ContextReport.Bar(100, 100, 10) == new string('█', 10)
                && ContextReport.Bar(1, 1, 1).Length == 4;               // 宽度夹取到 [4,60]

            // ② 显示宽度与中文对齐（CJK 记 2 列）
            var widthOk = ContextReport.DisplayWidth("系统提示") == 8
                && ContextReport.DisplayWidth("abc") == 3
                && ContextReport.DisplayWidth("工 作") == 5
                && ContextReport.PadRightDisplay("工具", 8) == "工具    ";

            // ③ 分类汇总：系统提示 / 历史摘要 / 对话 / 工具调用与结果 / 图片
            var hist = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "系统提示"),
                new(AuthorRole.System, AgentService.SummaryMarker + "摘要"),
                new(AuthorRole.User, "用户消息"),
                new(AuthorRole.Assistant, "助手回复"),
            };
            var callMsg = new ChatMessageContent(AuthorRole.Assistant, "调用工具");
            var toolCall = new FunctionCallContent("read_file", "FileSystemPlugin", "c1",
                new ToolArguments { ["path"] = "a.txt" });
            callMsg.Items.Add(toolCall);
            hist.Add(callMsg);
            var resultMsg = new ChatMessageContent(AuthorRole.Tool, "");
            resultMsg.Items.Add(new FunctionResultContent(toolCall, new string('x', 100)));
            hist.Add(resultMsg);
            var imgMsg = new ChatMessageContent(AuthorRole.User, "");
            imgMsg.Items.Add(new ImageContent(new byte[] { 1, 2, 3 }, "image/png"));
            hist.Add(imgMsg);

            var report = AgentService.SummarizeContext(hist, toolDefinitionUnits: 400, toolCount: 12, limit: 10000);
            var seg = report.Segments.ToDictionary(s => s.Name, s => s.Units);
            var summarizeOk = seg["系统提示"] == ContextReport.DisplayWidth("系统提示")   // 8
                && seg["历史摘要"] == ContextReport.DisplayWidth(AgentService.SummaryMarker + "摘要")
                && seg["对话消息"] == ContextReport.DisplayWidth("用户消息") + ContextReport.DisplayWidth("助手回复")
                    + ContextReport.DisplayWidth("调用工具")
                && seg["工具调用/结果"] > 100            // 100 个 ASCII 字符 + 函数名与参数
                && seg["图片"] == 1500
                && seg["工具定义"] == 400
                && report.Used == seg.Values.Sum()
                && report.Free == 10000 - report.Used
                && report.Messages == hist.Count - 1
                && report.Segments.First(s => s.Name == "工具定义").Detail == "12 个函数";

            // ④ 渲染：缩进树 / 中文列对齐 / 百分比 / 剩余空间 / 未设阈值
            var text = ContextReport.Format(report, barWidth: 12);
            var formatOk = text.Contains("上下文用量")
                && text.StartsWith("* 上下文用量", StringComparison.Ordinal)   // 区块标题槽
                && text.Split('\n').Skip(1).All(l => l.StartsWith("  - ", StringComparison.Ordinal))
                && !text.Contains('│') && !text.Contains('┌') && !text.Contains('└')
                && text.Contains("系统提示")
                && text.Contains("工具调用/结果")
                && text.Contains("工具定义")
                && text.Contains("12 个函数")
                && text.Contains("合计")
                && text.Contains("剩余空间")
                && text.Contains("10,000 单位")
                && text.Contains($"{report.Percent.ToString("0.0", CultureInfo.InvariantCulture)}%")
                && text.Contains("█")
                && !text.Contains("\r")
                // 中文名称按显示宽度补齐：条形图要在同一**显示列**开始（CJK 占 2 列，不能用字符下标）
                && text.Split('\n')
                    .Where(line => line.Contains('█') || line.Contains('░'))
                    .Select(line => ContextReport.DisplayWidth(line[..line.IndexOfAny(['█', '░'])]))
                    .Distinct().Count() == 1;

            var noLimitText = ContextReport.Format(new ContextReport.Report(report.Segments, 0, 3));
            var noLimitOk = noLimitText.Contains("未设阈值")
                && !noLimitText.Contains("剩余空间")
                && noLimitText.Contains("历史 3 条");

            // ⑤ 命令入口：候选清单里有 /context
            var commandOk = InputBuffer.CommandDefinitions.Any(c => c.Command == "/context");

            Console.WriteLine($"  条形图: {(barOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  显示宽度对齐: {(widthOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  分类汇总: {(summarizeOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  渲染: {(formatOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  未设阈值: {(noLimitOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令候选: {(commandOk ? "OK" : "FAIL")}");

            var okContext = barOk && widthOk && summarizeOk && formatOk && noLimitOk && commandOk;
            Console.WriteLine($"  【测试 3.63】{(okContext ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.64 任务清单查看（/todos）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.64】任务清单查看（/todos）");

            // ① 空清单：不打印空标题
            var emptyOk = TodoPlugin.Format(null) == "任务清单为空。"
                && TodoPlugin.Format([]) == "任务清单为空。";

            // ② 渲染：标题行带进度 + 缩进树 + 三种状态标记 + 完成项沉底 + 不画边框
            var listItems = new List<TodoPlugin.TodoItem>
            {
                new("读需求文档", "completed"),
                new("实现接口", "in_progress"),
                new("补测试", "pending"),
            };
            var listText = TodoPlugin.Format(listItems);
            var lines = listText.Split('\n');
            var renderOk = listText.StartsWith("* 任务清单 1/3 | 实现接口", StringComparison.Ordinal)
                && lines.Length == 4                                   // 标题 + 3 项，段内贴紧不空行
                && lines[1] == "  - [>] 实现接口"                       // 进行中排最前
                && lines[2] == "  - [ ] 补测试"                         // 待办居中、保持原顺序
                && lines[3] == "  - [v] 读需求文档"                     // 已完成沉底、对号不是叉号
                && !listText.Contains('│') && !listText.Contains('┌') && !listText.Contains('└')
                && !listText.Contains("\r");

            // ③ 长内容按显示宽度折行，续行缩进到正文列（4 列）
            var longTodo = new List<TodoPlugin.TodoItem> { new("补电站阀门代号并做双表路由与标准体系判定", "pending") };
            var wrappedTodo = TodoPlugin.Format(longTodo, 20).Split('\n');
            var wrapOk = wrappedTodo.Length > 3
                // 首行是标题、从第二条起才是条目（条目之间不空行），续行全部带缩进
                && wrappedTodo.Skip(1).All(l => l.StartsWith("  - ", StringComparison.Ordinal)
                    || l.StartsWith("    ", StringComparison.Ordinal))
                && wrappedTodo.All(l => TerminalUi.DisplayWidth(l) <= 20)
                // 宽度 0 = 不折行（管道/CI）：标题 + 一条
                && TodoPlugin.Format(longTodo).Split('\n').Length == 2;

            // ③b 上色：完成项绿色对号 + 灰色正文，进行中黄色；纯文本模式不带任何转义
            var coloredTodo = TodoPlugin.Format(listItems, 0, color: true).Split('\n');
            var colorOk = coloredTodo.Any(l => l.Contains("\x1b[92m[v]\x1b[0m", StringComparison.Ordinal))
                && coloredTodo.Any(l => l.Contains("\x1b[93m[>]\x1b[0m", StringComparison.Ordinal))
                && !listText.Contains('\x1b');

            // ④ 清空：写入后再清，状态与返回值
            var todo = new TodoPlugin();
            todo.TodoWrite("- [x] 已完成\n- [~] 进行中\n- [ ] 未开始");
            var beforeCount = todo.Items.Count;
            var clearText = todo.Clear();
            var clearOk = beforeCount == 3
                && todo.Items.Count == 0
                && clearText == "任务清单已清空。"
                && todo.TodoRead().Contains("任务清单为空");

            // ⑤ 命令候选
            var commandOk = InputBuffer.CommandDefinitions.Any(c => c.Command == "/todos");

            Console.WriteLine($"  空清单: {(emptyOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  渲染（标题进度 / 完成项沉底 / 无边框）: {(renderOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  长内容折行: {(wrapOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  状态标记上色: {(colorOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  清空: {(clearOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令候选: {(commandOk ? "OK" : "FAIL")}");

            var okTodos = emptyOk && renderOk && wrapOk && colorOk && clearOk && commandOk;
            Console.WriteLine($"  【测试 3.64】{(okTodos ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.65 输出风格（/output-style）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.65】输出风格（/output-style）");

            var styleDir = Path.Combine(Path.GetTempPath(), "skagent-style-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(styleDir);

            // ① 内置 + 自定义：内置 4 种；自定义 md 解析并入；同名自定义不覆盖内置
            File.WriteAllText(Path.Combine(styleDir, "reviewer.md"),
                "---\nname: reviewer\ndescription: 严格评审口吻\n---\n先说问题，再给结论。\n");
            File.WriteAllText(Path.Combine(styleDir, "concise.md"),
                "---\nname: concise\ndescription: 想覆盖内置\n---\n不该生效的正文\n");
            var styles = OutputStyleStore.Load([styleDir]);
            var loadOk = OutputStyleStore.BuiltIn.Count == 4
                && OutputStyleStore.BuiltIn.Select(s => s.Name).SequenceEqual(["default", "concise", "explanatory", "learning"])
                && styles.Any(s => s.Name == "reviewer" && s.Body.Contains("先说问题") && !s.IsBuiltIn)
                && !styles.First(s => s.Name == "concise").Body.Contains("不该生效")
                && OutputStyleStore.Parse("x.md", "---\nname: bad name\n---\nbody") is null
                && OutputStyleStore.Parse("x.md", "---\nname: empty\n---\n   \n") is null;

            // ② 查找：大小写不敏感；空名按 default；未知返回 null
            var findOk = OutputStyleStore.Find(styles, "CONCISE")?.Name == "concise"
                && OutputStyleStore.Find(styles, "  ")?.Name == OutputStyleStore.DefaultName
                && OutputStyleStore.Find(styles, "REVIEWER")?.Name == "reviewer"
                && OutputStyleStore.Find(styles, "nope") is null;

            // ③ 注入：default / null 不产生分节正文；其它风格返回正文
            var sectionOk = OutputStyleStore.BuildSection(null).Length == 0
                && OutputStyleStore.BuildSection(OutputStyleStore.Find(styles, "default")).Length == 0
                && OutputStyleStore.BuildSection(OutputStyleStore.Find(styles, "concise")).Contains("先给结论")
                && OutputStyleStore.BuildSection(OutputStyleStore.Find(styles, "reviewer")).Contains("先说问题");

            // ④ 列表：当前项打 *，标注内置/自定义，未知当前值回退 default
            var listText = OutputStyleStore.FormatList(styles, "no-such-style");
            var listOk = listText.Contains("* default（内置）")
                && listText.Contains("  - reviewer（自定义）")
                && listText.Contains("  - explanatory（内置）")
                && OutputStyleStore.FormatList(styles, "concise").Contains("* concise（内置）")
                && !listText.Contains("\r");

            // ⑤ 命令候选 + 配置默认值
            var commandOk = InputBuffer.CommandDefinitions.Any(c => c.Command == "/output-style")
                && new AgentSettings().OutputStyle == OutputStyleStore.DefaultName;

            try { Directory.Delete(styleDir, recursive: true); } catch { /* 临时目录清理失败不影响结论 */ }

            Console.WriteLine($"  内置与自定义: {(loadOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  查找: {(findOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  注入: {(sectionOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  列表: {(listOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令候选: {(commandOk ? "OK" : "FAIL")}");

            var okStyles = loadOk && findOk && sectionOk && listOk && commandOk;
            Console.WriteLine($"  【测试 3.65】{(okStyles ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.66 备用模型（--fallback-model）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.66】备用模型（--fallback-model）");

            // ① 参数解析与配置覆盖（缺值报错）
            var parsed = CliOptions.Parse(["--fallback-model", " back up "]);
            var parsedSettings = new AgentSettings();
            parsed.Apply(parsedSettings);
            var parseOk = parsed.Error is null
                && parsed.FallbackModel == "back up"
                && parsedSettings.FallbackModel == "back up"
                && CliOptions.Parse(["--fallback-model"]).Error?.Contains("--fallback-model") == true
                && CliOptions.Usage().Contains("--fallback-model");

            // ② 不可用判定：429/5xx/连接失败/超时 → 可回退；4xx/普通异常 → 不回退
            var unavailableOk =
                AgentService.IsModelUnavailable(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests))
                && AgentService.IsModelUnavailable(new HttpRequestException("boom", null, HttpStatusCode.BadGateway))
                && AgentService.IsModelUnavailable(new HttpRequestException("down"))
                && AgentService.IsModelUnavailable(new TimeoutException("slow"))
                && AgentService.IsModelUnavailable(new OperationCanceledException())
                && AgentService.IsModelUnavailable(new InvalidOperationException("wrap",
                    new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable)))
                && !AgentService.IsModelUnavailable(new HttpRequestException("bad", null, HttpStatusCode.BadRequest))
                && !AgentService.IsModelUnavailable(new HttpRequestException("auth", null, HttpStatusCode.Unauthorized))
                && !AgentService.IsModelUnavailable(new InvalidOperationException("plain"))
                && !AgentService.IsModelUnavailable(null);

            // ③ 异常摘要：压成单行、超长截断、空消息回退类型名
            var summarizeOk = AgentService.SummarizeException(new Exception("第一行\n第二行")) == "第一行 第二行"
                && AgentService.SummarizeException(new Exception(new string('x', 500))).EndsWith("…")
                && AgentService.SummarizeException(new InvalidOperationException("")).Contains("InvalidOperationException");

            // ④ 超时 vs 用户取消：HttpClient.Timeout 到期也是 OperationCanceledException，
            //    只能靠调用方令牌是否已取消来区分（会话 20261027-175104 的 24 次「自己中断」全是 120s 超时）
            var cancelledToken = new CancellationToken(canceled: true);
            var timeoutOk =
                AgentService.IsModelTimeout(new TaskCanceledException("timed out"), CancellationToken.None)
                && AgentService.IsModelTimeout(new OperationCanceledException(), CancellationToken.None)
                && AgentService.IsModelTimeout(new TimeoutException("slow"), CancellationToken.None)
                && AgentService.IsModelTimeout(new InvalidOperationException("wrap", new TaskCanceledException()), CancellationToken.None)
                && !AgentService.IsModelTimeout(new OperationCanceledException(), cancelledToken)
                && !AgentService.IsModelTimeout(new InvalidOperationException("plain"), CancellationToken.None)
                && !AgentService.IsModelTimeout(null, CancellationToken.None)
                // 独立异常类型：不能被入口的 catch (OperationCanceledException) 当成用户中断
                && !typeof(OperationCanceledException).IsAssignableFrom(typeof(ModelTimeoutException));

            Console.WriteLine($"  参数解析: {(parseOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  不可用判定: {(unavailableOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  异常摘要: {(summarizeOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  超时与取消区分: {(timeoutOk ? "OK" : "FAIL")}");

            var okFallback = parseOk && unavailableOk && summarizeOk && timeoutOk;
            Console.WriteLine($"  【测试 3.66】{(okFallback ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.67 子代理管理（/agents new|edit|delete）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.67】子代理管理（/agents new|edit|delete）");

            // ① 子命令解析：list/show/new/edit/delete 与别名
            var listEmpty = AgentService.ParseAgentsCommand("");
            var listAlias = AgentService.ParseAgentsCommand("  list ");
            var show = AgentService.ParseAgentsCommand("reviewer");
            var create = AgentService.ParseAgentsCommand("new reviewer description=\"只读 评审\" tools=read_file,grep");
            var edit = AgentService.ParseAgentsCommand("edit reviewer tools=");
            var delete = AgentService.ParseAgentsCommand("rm reviewer");
            var help = AgentService.ParseAgentsCommand("help");
            var okParse = listEmpty == ("list", "", "") && listAlias == ("list", "", "")
                && show == ("show", "reviewer", "")
                && create == ("new", "reviewer", "description=\"只读 评审\" tools=read_file,grep")
                && edit == ("edit", "reviewer", "tools=")
                && delete == ("delete", "reviewer", "")
                && help.Action == "help";

            // ② 字段解析：引号含空格/空值/未知键/缺等号/引号未闭合
            var (fields, fieldErr) = AgentService.ParseAgentFields(
                "description=\"只读 评审\" tools=read_file,FileSystemPlugin.grep model=m1 prompt=\"你是评审员\"");
            var (cleared, clearedErr) = AgentService.ParseAgentFields("tools=");
            var okFields = fieldErr is null
                && fields["description"] == "只读 评审"
                && fields["tools"] == "read_file,FileSystemPlugin.grep"
                && fields["model"] == "m1" && fields["prompt"] == "你是评审员"
                && clearedErr is null && cleared["tools"] == ""
                && AgentService.ParseAgentFields("unknown=1").Error?.Contains("未知字段") == true
                && AgentService.ParseAgentFields("tools").Error?.Contains("key=value") == true
                && AgentService.ParseAgentFields("description=\"没闭合").Error == "引号未闭合"
                && AgentService.ParseAgentFields("").Error is null;

            // ③ 名字校验 + 生成文件能被 Parse 读回（工具归一化、空字段省略）
            var markdown = AgentDefinitionStore.BuildMarkdown(
                "reviewer", "只读 评审", "read_file, FileSystemPlugin.grep, read_file", "m-fast", "  你是严格的评审员。  ");
            var roundTrip = AgentDefinitionStore.Parse("reviewer.md", markdown);
            var okName = AgentDefinitionStore.IsValidName("reviewer")
                && AgentDefinitionStore.IsValidName("评审员")
                && !AgentDefinitionStore.IsValidName("")
                && !AgentDefinitionStore.IsValidName("bad name")
                && !AgentDefinitionStore.IsValidName("bad/name")
                && !AgentDefinitionStore.IsValidName(new string('x', 41))
                && AgentDefinitionStore.IsValidName(new string('x', 40));

            var bare = AgentDefinitionStore.BuildMarkdown("minimal", null, null, null, "做活。");
            var bareParsed = AgentDefinitionStore.Parse("minimal.md", bare);
            var okRoundTrip = roundTrip is not null
                && roundTrip.Name == "reviewer"
                && roundTrip.Description == "只读 评审"
                && roundTrip.Tools.SequenceEqual(["read_file", "grep"])
                && roundTrip.Model == "m-fast"
                && roundTrip.SystemPrompt == "你是严格的评审员。"
                && bareParsed is not null
                && bareParsed.Tools.Count == 0 && bareParsed.Model == ""
                && !bare.Contains("description:") && !bare.Contains("tools:") && !bare.Contains("model:");

            // ④ 默认系统提示：包含名字与描述，且不为空
            var defaultPrompt = AgentService.DefaultAgentPrompt("reviewer", "只读评审。");
            var okDefault = defaultPrompt.Contains("reviewer")
                && defaultPrompt.Contains("只读评审")
                && defaultPrompt.Contains("客观验证")
                && AgentService.DefaultAgentPrompt("x", null).Length > 0;

            // ⑤ 命令候选与说明
            var suggestion = InputBuffer.MatchCommands("/agents").First(c => c.Command == "/agents");
            var okSuggestion = suggestion.Args.Contains("new") && suggestion.Description.Contains("管理");

            Console.WriteLine($"  子命令解析: {(okParse ? "OK" : "FAIL")}");
            Console.WriteLine($"  字段解析: {(okFields ? "OK" : "FAIL")}");
            Console.WriteLine($"  名字校验: {(okName ? "OK" : "FAIL")}");
            Console.WriteLine($"  文件生成与读回: {(okRoundTrip ? "OK" : "FAIL")}");
            Console.WriteLine($"  默认系统提示: {(okDefault ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令候选: {(okSuggestion ? "OK" : "FAIL")}");

            var okAgents = okParse && okFields && okName && okRoundTrip && okDefault && okSuggestion;
            Console.WriteLine($"  【测试 3.67】{(okAgents ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.68 费用上限（--max-budget-usd）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.68】费用上限（--max-budget-usd）");

            // ① 参数解析：小数、$ 前缀、配置覆盖、非法与缺值
            var budgetParsed = CliOptions.Parse(["--max-budget-usd", "$0.25"]);
            var budgetSettings = new AgentSettings();
            budgetParsed.Apply(budgetSettings);
            var parseOk = budgetParsed.Error is null
                && budgetParsed.MaxBudgetUsd == 0.25m
                && budgetSettings.MaxBudgetUsd == 0.25m
                && CliOptions.Parse(["--max-budget-usd=2.5"]).MaxBudgetUsd == 2.5m
                && CliOptions.Parse(["--max-budget-usd"]).Error?.Contains("缺少金额") == true
                && CliOptions.Parse(["--max-budget-usd", "abc"]).Error?.Contains("需要正数") == true
                && CliOptions.Parse(["--max-budget-usd", "0"]).Error?.Contains("需要正数") == true
                // "-1" 会被当成新选项（缺值），总之必须报错且指向本选项
                && CliOptions.Parse(["--max-budget-usd", "-1"]).Error?.Contains("--max-budget-usd") == true
                && CliOptions.Usage().Contains("--max-budget-usd");

            // ② 上限判定：未设置/未算出费用 → 不拦；达到或超过 → 返回提示
            var noLimit = AgentService.IsBudgetExceeded(0m, 1m) is null;
            var noCost = AgentService.IsBudgetExceeded(1m, null) is null;
            var under = AgentService.IsBudgetExceeded(1m, 0.99m) is null;
            var exactly = AgentService.IsBudgetExceeded(1m, 1m);
            var over = AgentService.IsBudgetExceeded(0.5m, 0.75m);
            var judgeOk = noLimit && noCost && under
                && exactly is not null && exactly.Contains("上限") && exactly.Contains("$1")
                && over is not null && over.Contains("$0.5") && over.Contains("$0.75");

            // ③ 异常类型可用于区分「费用停止」与普通故障
            var ex = new BudgetExceededException("已超限");
            var exceptionOk = ex is Exception && ex.Message == "已超限";

            Console.WriteLine($"  参数解析: {(parseOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  上限判定: {(judgeOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  异常类型: {(exceptionOk ? "OK" : "FAIL")}");

            var okBudget = parseOk && judgeOk && exceptionOk;
            Console.WriteLine($"  【测试 3.68】{(okBudget ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.69 结构化输出（--json-schema）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.69】结构化输出（--json-schema）");

            // ① schema 解析：对象 / 布尔 / 非法 / 空 / 非对象非布尔
            var okObject = JsonSchemaValidator.ParseSchema(
                "{\"type\":\"object\"}", out var objectError) is JsonObject && objectError is null;
            var okFlags = JsonSchemaValidator.ParseSchema("true", out _) is JsonValue
                && JsonSchemaValidator.ParseSchema(" false ", out _) is JsonValue;
            var okBad = JsonSchemaValidator.ParseSchema("{bad", out var badError) is null
                && badError?.Contains("不是合法 JSON") == true;
            var okEmpty = JsonSchemaValidator.ParseSchema("  ", out var emptyError) is null
                && emptyError == "schema 为空";
            var okArray = JsonSchemaValidator.ParseSchema("[1,2]", out var arrayError) is null
                && arrayError?.Contains("JSON 对象") == true;
            var okParseAll = okObject && okFlags && okBad && okEmpty && okArray;

            // ② 围栏剥离与提示生成
            var fenced = JsonSchemaValidator.StripFences("```json\n{\"a\":1}\n```");
            var okFence = fenced == "{\"a\":1}";
            var instruction = JsonSchemaValidator.BuildInstruction("{\"type\":\"object\"}");
            var okInstruction = instruction.Contains("<json-schema>")
                && instruction.Contains("{\"type\":\"object\"}")
                && instruction.Contains("只输出 JSON");

            // ③ 校验：通过 + 各类失败都要带路径
            var schema = JsonSchemaValidator.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "name": { "type": "string" },
                "age": { "type": "integer" },
                "tags": { "type": "array", "items": { "type": "string" } },
                "level": { "enum": ["junior", "senior"] }
              },
              "required": ["name", "age"]
            }
            """, out _);

            static JsonNode? V(string text) => JsonNode.Parse(text);

            var pass = JsonSchemaValidator.Validate(schema,
                V("{\"name\":\"张三\",\"age\":30,\"tags\":[\"a\"],\"level\":\"senior\"}"));
            var intLiteral = JsonSchemaValidator.Validate(schema, V("{\"name\":\"a\",\"age\":4.0}"));
            var missing = JsonSchemaValidator.Validate(schema, V("{\"name\":\"a\"}"));
            var wrongType = JsonSchemaValidator.Validate(schema, V("{\"name\":1,\"age\":30}"));
            var wrongEnum = JsonSchemaValidator.Validate(schema, V("{\"name\":\"a\",\"age\":1,\"level\":\"expert\"}"));
            var wrongItem = JsonSchemaValidator.Validate(schema, V("{\"name\":\"a\",\"age\":1,\"tags\":[1]}"));
            var fractional = JsonSchemaValidator.Validate(schema, V("{\"name\":\"a\",\"age\":4.5}"));
            var falseSchema = JsonSchemaValidator.ParseSchema("false", out _);
            var okValidate = pass.Ok && pass.Errors.Count == 0
                && intLiteral.Ok
                && !missing.Ok && missing.Errors.Any(e => e.Contains("缺少必需字段 age"))
                && !wrongType.Ok && wrongType.Errors.Any(e => e.StartsWith("$.name:") && e.Contains("string"))
                && !wrongEnum.Ok && wrongEnum.Errors.Any(e => e.StartsWith("$.level:") && e.Contains("取值必须是"))
                && !wrongItem.Ok && wrongItem.Errors.Any(e => e.StartsWith("$.tags[0]:"))
                && !fractional.Ok && fractional.Errors.Any(e => e.StartsWith("$.age:"))
                && !JsonSchemaValidator.Validate(falseSchema, V("1")).Ok
                && JsonSchemaValidator.Validate(JsonSchemaValidator.ParseSchema("true", out _), V("1")).Ok
                // 错误条数有上限，避免长报告淹没终端
                && JsonSchemaValidator.Validate(schema,
                       V("{\"name\":1,\"age\":\"x\",\"tags\":[1],\"level\":\"zz\"}")).Errors.Count
                   <= JsonSchemaValidator.MaxErrors;

            // ④ 输出解析：代码围栏也能宽容处理，非法 / 空输出给出原因
            var okOutputParse =
                JsonSchemaValidator.TryParseOutput("```json\n{\"a\":1}\n```", out var parsed, out _)
                && parsed is not null && parsed.ToJsonString() == "{\"a\":1}"
                && !JsonSchemaValidator.TryParseOutput("这不是 JSON", out _, out var outError)
                && outError is not null
                && !JsonSchemaValidator.TryParseOutput("   ", out _, out var emptyOutError)
                && emptyOutError == "模型输出为空";
            var normalized = JsonSchemaValidator.Normalize(JsonNode.Parse("{\"a\":1}"));
            var okNormalize = normalized.Contains("\n  \"a\": 1") && JsonSchemaValidator.Normalize(null) == "null";

            // ⑤ 命令行：内联 / @文件 / 仅 -p / 各类非法输入 / 结果负载带 structured_output
            var schemaFile = Path.Combine(Path.GetTempPath(), $"skagent-schema-{Guid.NewGuid():N}.json");
            File.WriteAllText(schemaFile,
                "{\"type\":\"object\",\"required\":[\"ok\"]}", new UTF8Encoding(false));
            try
            {
                var inline = CliOptions.Parse(["-p", "任务", "--json-schema", "{\"type\":\"object\"}"]);
                var inlineEq = CliOptions.Parse(["-p", "任务", "--json-schema={\"type\":\"string\"}"]);
                var fromFile = CliOptions.Parse(["-p", "任务", "--json-schema", "@" + schemaFile]);
                var interactive = CliOptions.Parse(["--json-schema", "{\"type\":\"object\"}"]);
                var cliOk = inline.Error is null && inline.JsonSchema == "{\"type\":\"object\"}"
                    && inlineEq.Error is null && inlineEq.JsonSchema == "{\"type\":\"string\"}"
                    && fromFile.Error is null && fromFile.JsonSchema?.Contains("\"required\"") == true
                    && CliOptions.Parse(["-p", "t", "--json-schema"]).Error?.Contains("缺少 schema") == true
                    && CliOptions.Parse(["-p", "t", "--json-schema", "not-json"]).Error?.Contains("不是有效 schema") == true
                    && CliOptions.Parse(["-p", "t", "--json-schema", "@no-such-file.json"]).Error?.Contains("文件不存在") == true
                    && interactive.Error?.Contains("只能配合") == true
                    && CliOptions.Usage().Contains("--json-schema");

                var withNode = CliOptions.FormatJson("{\"ok\": true}", "s1", "m1",
                    TokenUsage.Zero, null, false, structuredOutput: JsonNode.Parse("{\"ok\":true}"));
                var withoutNode = CliOptions.FormatJson("done", "s1", "m1", TokenUsage.Zero, null, false);
                var okPayload = withNode.Contains("\"structured_output\"")
                    && withNode.Contains("\"ok\": true")
                    && !withoutNode.Contains("structured_output");

                Console.WriteLine($"  schema 解析: {(okParseAll ? "OK" : "FAIL")}");
                Console.WriteLine($"  围栏与提示: {(okFence && okInstruction ? "OK" : "FAIL")}");
                Console.WriteLine($"  校验结果: {(okValidate ? "OK" : "FAIL")}");
                Console.WriteLine($"  输出解析: {(okOutputParse && okNormalize ? "OK" : "FAIL")}");
                Console.WriteLine($"  命令行与负载: {(cliOk && okPayload ? "OK" : "FAIL")}");

                var okSchema = okParseAll && okFence && okInstruction && okValidate
                    && okOutputParse && okNormalize && cliOk && okPayload;
                Console.WriteLine($"  【测试 3.69】{(okSchema ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { File.Delete(schemaFile); } catch { /* 清理失败不影响结果 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.70 派生会话（--fork-session）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.70】派生会话（--fork-session）");

            // ① 参数解析：必须配合续聊入口，否则没有可派生的源
            var forkWithResume = CliOptions.Parse(["--resume", "abc", "--fork-session"]);
            var forkWithContinue = CliOptions.Parse(["-c", "--fork-session"]);
            var forkAlone = CliOptions.Parse(["--fork-session"]);
            var okForkCli = forkWithResume.Error is null && forkWithResume.ForkSession
                && forkWithContinue.Error is null && forkWithContinue.ForkSession
                && forkAlone.Error?.Contains("--fork-session") == true
                && !CliOptions.Parse([]).ForkSession
                && CliOptions.Usage().Contains("--fork-session");

            // ② 会话存储：复制到新 ID，原文件保持不变
            var forkRoot = Path.Combine(Path.GetTempPath(), "skagent-fork-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(forkRoot);
            try
            {
                var sourceId = "20260101-000000";
                var sourceFile = Path.Combine(forkRoot, sourceId + ".jsonl");
                var original = "{\"role\":\"user\",\"ts\":\"2026-01-01T00:00:00\",\"content\":\"第一句\"}\n"
                             + "{\"role\":\"assistant\",\"ts\":\"2026-01-01T00:00:01\",\"content\":\"回答\"}\n";
                File.WriteAllText(sourceFile, original, new UTF8Encoding(false));

                var forked = new SessionStore(forkRoot, sourceId, fork: true);
                var forkedFile = Path.Combine(forkRoot, forked.SessionId + ".jsonl");
                var copiedLines = forked.LoadRawLines();
                var forkOk = forked.SessionId != sourceId
                    && forked.ForkedFrom == sourceId && forked.ForkCopied
                    && File.Exists(forkedFile)
                    && File.ReadAllText(sourceFile) == original
                    && copiedLines.Count == 2 && copiedLines[0].Contains("第一句");

                // 往新会话追加不影响源文件（源可能还在别处使用，绝不能写回）
                forked.AppendUser("新的一句");
                var isolated = File.ReadAllText(sourceFile) == original
                    && forked.LoadRawLines().Count == 3;

                // 源不存在：退化为全新会话，不崩溃、也不假装复制成功
                var missing = new SessionStore(forkRoot, "no-such-session", fork: true);
                var missingOk = missing.ForkedFrom == "no-such-session" && !missing.ForkCopied
                    && missing.SessionId != "no-such-session"
                    && !File.Exists(Path.Combine(forkRoot, "no-such-session.jsonl"));

                // 不派生时行为不变：仍直接用原会话 ID 与文件
                var resumed = new SessionStore(forkRoot, sourceId);
                var plainResume = resumed.SessionId == sourceId && resumed.ForkedFrom is null
                    && resumed.LoadRawLines().Count == 2;

                // 同一秒内连续派生也不会撞 ID（否则第二个会覆盖第一个）
                var first = new SessionStore(forkRoot, sourceId, fork: true);
                var second = new SessionStore(forkRoot, sourceId, fork: true);
                var uniqueIds = first.SessionId != second.SessionId && first.SessionId != sourceId;

                // 续聊历史必须以系统提示开头：否则刷新清单时会把第一条用户消息覆盖掉（模型「失忆」）
                var rebuilt = AgentService.BuildResumedHistory(
                    File.ReadAllLines(sourceFile, Encoding.UTF8),
                    new ChatMessageContent(AuthorRole.System, "系统提示"));
                var resumedOk = rebuilt.Count == 3
                    && rebuilt[0].Role == AuthorRole.System
                    && rebuilt[1].Role == AuthorRole.User
                    && (rebuilt[1].Content ?? "").Contains("第一句")
                    && rebuilt[2].Role == AuthorRole.Assistant;

                Console.WriteLine($"  参数解析: {(okForkCli ? "OK" : "FAIL")}");
                Console.WriteLine($"  复制与隔离: {(forkOk && isolated ? "OK" : "FAIL")}");
                Console.WriteLine($"  源不存在: {(missingOk ? "OK" : "FAIL")}");
                Console.WriteLine($"  普通续聊不变: {(plainResume ? "OK" : "FAIL")}");
                Console.WriteLine($"  会话 ID 唯一: {(uniqueIds ? "OK" : "FAIL")}");
                Console.WriteLine($"  续聊历史含系统提示: {(resumedOk ? "OK" : "FAIL")}");

                var okFork = okForkCli && forkOk && isolated && missingOk && plainResume
                    && uniqueIds && resumedOk;
                Console.WriteLine($"  【测试 3.70】{(okFork ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(forkRoot, recursive: true); } catch { /* 清理失败不影响结果 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.71 不落盘会话（--no-session-persistence）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.71】不落盘会话（--no-session-persistence）");

            // ① 参数解析：只在无界面模式有意义，且不能与续聊入口同时给
            var noPersist = CliOptions.Parse(["-p", "任务", "--no-session-persistence"]);
            var noPersistUnset = CliOptions.Parse(["-p", "任务"]);
            var noPersistWithResume = CliOptions.Parse(["-p", "任务", "--resume", "abc", "--no-session-persistence"]);
            var noPersistWithContinue = CliOptions.Parse(["-p", "任务", "-c", "--no-session-persistence"]);
            var noPersistInteractive = CliOptions.Parse(["--no-session-persistence"]);
            var okNoPersistCli = noPersist.Error is null && noPersist.NoSessionPersistence
                && !noPersistUnset.NoSessionPersistence
                && noPersistWithResume.Error?.Contains("--no-session-persistence") == true
                && noPersistWithContinue.Error?.Contains("--no-session-persistence") == true
                && noPersistInteractive.Error?.Contains("只能配合") == true
                && CliOptions.Usage().Contains("--no-session-persistence");

            var noPersistRoot = Path.Combine(Path.GetTempPath(), "skagent-nopersist-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(noPersistRoot);
            try
            {
                var existing = Path.Combine(noPersistRoot, "20260101-000000.jsonl");
                File.WriteAllText(existing,
                    "{\"role\":\"user\",\"ts\":\"2026-01-01T00:00:00\",\"content\":\"旧会话\"}\n",
                    new UTF8Encoding(false));
                var filesBefore = Directory.GetFiles(noPersistRoot).Length;

                // ② 写入全部空操作：不建文件、不写内容，载入为空、回退为 0
                var ephemeral = new SessionStore(noPersistRoot, persist: false);
                var ephemeralFile = Path.Combine(noPersistRoot, ephemeral.SessionId + ".jsonl");
                ephemeral.AppendUser("这句不该落盘");
                ephemeral.AppendAssistant("回复也不该落盘");
                ephemeral.AppendToolCall("p", "f", new SKAgent.Llm.ToolArguments { ["a"] = 1 });
                ephemeral.AppendToolResult("p", "f", "结果");
                ephemeral.AppendMeta("摘要");
                var noWrites = !ephemeral.PersistEnabled
                    && ephemeral.SessionId.StartsWith("ephemeral-", StringComparison.Ordinal)
                    && !File.Exists(ephemeralFile)
                    && ephemeral.LoadRawLines().Count == 0
                    && ephemeral.TrimTrailing(1) == 0
                    && Directory.GetFiles(noPersistRoot).Length == filesBefore
                    && File.ReadAllText(existing).Contains("旧会话");   // 同目录的既有会话也不受影响

                // ③ 默认仍落盘（不误伤正常调用）
                var persistent = new SessionStore(noPersistRoot);
                persistent.AppendUser("这句要落盘");
                var stillPersists = persistent.PersistEnabled
                    && !persistent.SessionId.StartsWith("ephemeral-", StringComparison.Ordinal)
                    && File.Exists(Path.Combine(noPersistRoot, persistent.SessionId + ".jsonl"))
                    && persistent.LoadRawLines().Count == 2   // user + session/title（首条消息派生的标题事件）
                    && persistent.Title == "这句要落盘"
                    && persistent.TrimTrailing(1) == 1;       // 只回退对话记录，标题事件不计数

                Console.WriteLine($"  参数解析: {(okNoPersistCli ? "OK" : "FAIL")}");
                Console.WriteLine($"  写入全部空操作: {(noWrites ? "OK" : "FAIL")}");
                Console.WriteLine($"  默认仍落盘: {(stillPersists ? "OK" : "FAIL")}");

                var okNoPersist = okNoPersistCli && noWrites && stillPersists;
                Console.WriteLine($"  【测试 3.71】{(okNoPersist ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(noPersistRoot, recursive: true); } catch { /* 清理失败不影响结果 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.72 状态栏模板（/statusline）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.72】状态栏模板（/statusline）");

            var data = new StatusLineFormatter.Data(
                "deepseek-v4", "20260101-000000", "E:/work", "42%", 2, 5, 0.0012m,
                new TokenUsage(100, 50, 0, 0, 1));

            // ① 默认模板：模型 | 上下文 | 待办
            var defaultLine = StatusLineFormatter.Format(null, data);
            var okDefault = defaultLine == "deepseek-v4 | 上下文 42% | 待办 2/5"
                && StatusLineFormatter.Format("   ", data) == defaultLine;

            // ② 六个占位符全部替换（含费用格式化）
            var all = StatusLineFormatter.Format(
                "{model}|{context}|{todos}|{cost}|{session}|{dir}", data);
            var okAllPlaceholders = all == "deepseek-v4|42%|2/5|$0.0012|20260101-000000|E:/work";

            // ③ 占位符大小写不敏感；未知占位符原样保留；换行压平（状态栏只能占一行）
            var odd = StatusLineFormatter.Format("{MODEL}\n{unknown}", data);
            var okTolerant = odd == "deepseek-v4 {unknown}" && !odd.Contains('\n');

            // ④ off 关闭（大小写/空白不敏感）
            var okOff = StatusLineFormatter.IsOff(" OFF ")
                && StatusLineFormatter.Format("off", data).Length == 0
                && StatusLineFormatter.Format(" Off ", data).Length == 0;

            // ⑤ 空清单与未配置单价：用 "-" 占位，不打印误导性的 0/0 或 $0
            var emptyData = new StatusLineFormatter.Data(
                "m", "s", "d", "0 单位", 0, 0, null, TokenUsage.Zero);
            var okEmpty = StatusLineFormatter.Format("{todos}/{cost}", emptyData) == "-/-";

            // ⑥ 上下文短描述：有阈值用百分比，无阈值用估算单位
            var okContext = StatusLineFormatter.FormatContext(new AgentService.ContextUsage(12345, 60000, 3)) == "21%"
                && StatusLineFormatter.FormatContext(new AgentService.ContextUsage(12345, 0, 3)) == "12,345 单位";

            // ⑦ 命令已登记（有命令但按不出来 / 提示里找不到，都是同一类漏改）
            var okCommand = InputBuffer.CommandDefinitions.Any(c => c.Command == "/statusline")
                && InputBuffer.MatchCommands("/status").Any(c => c.Command == "/statusline");

            Console.WriteLine($"  默认模板: {(okDefault ? "OK" : "FAIL")}");
            Console.WriteLine($"  占位符替换: {(okAllPlaceholders ? "OK" : "FAIL")}");
            Console.WriteLine($"  大小写/未知/换行: {(okTolerant ? "OK" : "FAIL")}");
            Console.WriteLine($"  off 关闭: {(okOff ? "OK" : "FAIL")}");
            Console.WriteLine($"  空清单与无单价: {(okEmpty ? "OK" : "FAIL")}");
            Console.WriteLine($"  上下文短描述: {(okContext ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令已登记: {(okCommand ? "OK" : "FAIL")}");

            var okStatusLine = okDefault && okAllPlaceholders && okTolerant && okOff
                && okEmpty && okContext && okCommand;
            Console.WriteLine($"  【测试 3.72】{(okStatusLine ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.73 设置来源（--setting-sources + 用户级设置层）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.73】设置来源（--setting-sources + 用户级设置层）");

            // ① 参数解析：未指定 = null（默认 project+local）；显式空 = 全关；可组合；非法词/缺值报错
            var defaultSources = CliOptions.Parse(["-p", "任务"]);
            var allSources = CliOptions.Parse(["-p", "任务", "--setting-sources", "user,project,local"]);
            var disabledSources = CliOptions.Parse(["-p", "任务", "--setting-sources="]);
            var partialSources = CliOptions.Parse(["-p", "任务", "--setting-sources", "User , LOCAL"]);
            var badSources = CliOptions.Parse(["-p", "任务", "--setting-sources", "user,remote"]);
            var missingSources = CliOptions.Parse(["-p", "任务", "--setting-sources"]);
            var okSourceCli = defaultSources.SettingSources is null
                && allSources.SettingSources == SettingsLayers.SettingSources.All
                && disabledSources.SettingSources == SettingsLayers.SettingSources.None
                && partialSources.SettingSources == (SettingsLayers.SettingSources.User | SettingsLayers.SettingSources.Local)
                && badSources.Error?.Contains("--setting-sources") == true
                && missingSources.Error?.Contains("--setting-sources") == true
                && CliOptions.Usage().Contains("--setting-sources");

            // ② 解析/描述辅助（纯函数）
            var okSourceHelpers =
                SettingsLayers.TryParseSources(null, out var noneSources, out var noneError)
                && noneSources == SettingsLayers.SettingSources.None && noneError is null
                && SettingsLayers.TryParseSources("all", out var allFlag, out _)
                && allFlag == SettingsLayers.SettingSources.All
                && SettingsLayers.DescribeSources(SettingsLayers.SettingSources.All) == "user+project+local"
                && SettingsLayers.DescribeSources(SettingsLayers.SettingSources.None) == "（无）";

            // ③ 层序：user < project < local（只覆盖写了的字段）
            var sourceRoot = Path.Combine(Path.GetTempPath(), "skagent-sources-" + Guid.NewGuid().ToString("N")[..8]);
            var sourceHome = Path.Combine(sourceRoot, "home");
            var sourceWork = Path.Combine(sourceRoot, "work");
            var projectDir = Path.Combine(sourceWork, ".claude");
            var userDir = Path.Combine(sourceHome, ".claude");
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(userDir);
            try
            {
                File.WriteAllText(Path.Combine(userDir, "settings.json"),
                    """{"Model":"user-model","MaxToolSteps":11,"StatusLine":"from-user"}""");
                File.WriteAllText(Path.Combine(projectDir, "settings.json"),
                    """{"Model":"project-model"}""");
                File.WriteAllText(Path.Combine(projectDir, "settings.local.json"),
                    """{"MaxToolSteps":33}""");

                var ordered = new AgentSettings();
                var orderedLayers = SettingsLayers.ApplyAll(
                    ordered, sourceWork, SettingsLayers.SettingSources.All, sourceHome);
                var okOrder = orderedLayers.Count == 3
                    && orderedLayers[0].Label == "~/.claude/settings.json"
                    && ordered.Model == "project-model"      // project 覆盖 user
                    && ordered.MaxToolSteps == 33            // local 覆盖 user
                    && ordered.StatusLine == "from-user"     // 只有 user 写了
                    && SettingsLayers.Describe(orderedLayers[0], sourceWork).StartsWith("~/.claude/settings.json");

                // ④ 默认（不传 sources）不含用户级：用户文件里的 Model 不生效
                var defaulted = new AgentSettings();
                var defaultLayers = SettingsLayers.ApplyAll(defaulted, sourceWork);
                var okDefaultSources = defaultLayers.Count == 2
                    && defaulted.Model == "project-model"
                    && defaulted.MaxToolSteps == 33
                    && defaulted.StatusLine is null;

                // ⑤ 只启用某一层 / 全部关闭
                var onlyUser = new AgentSettings();
                SettingsLayers.ApplyAll(onlyUser, sourceWork, SettingsLayers.SettingSources.User, sourceHome);
                var onlyProject = new AgentSettings();
                SettingsLayers.ApplyAll(onlyProject, sourceWork, SettingsLayers.SettingSources.Project, sourceHome);
                var disabled = new AgentSettings();
                var disabledLayers = SettingsLayers.ApplyAll(
                    disabled, sourceWork, SettingsLayers.SettingSources.None, sourceHome);
                var okSourceSelection = onlyUser.Model == "user-model" && onlyUser.MaxToolSteps == 11
                    && onlyProject.Model == "project-model" && onlyProject.MaxToolSteps == 150
                    && disabledLayers.Count == 0
                    && disabled.Model == "deepseek-v4-flash";

                Console.WriteLine($"  参数解析: {(okSourceCli ? "OK" : "FAIL")}");
                Console.WriteLine($"  解析/描述辅助: {(okSourceHelpers ? "OK" : "FAIL")}");
                Console.WriteLine($"  层序 user<project<local: {(okOrder ? "OK" : "FAIL")}");
                Console.WriteLine($"  默认不含用户级: {(okDefaultSources ? "OK" : "FAIL")}");
                Console.WriteLine($"  单层与全关: {(okSourceSelection ? "OK" : "FAIL")}");

                var okSettingSources = okSourceCli && okSourceHelpers && okOrder
                    && okDefaultSources && okSourceSelection;
                Console.WriteLine($"  【测试 3.73】{(okSettingSources ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(sourceRoot, recursive: true); } catch { /* 清理失败不影响结果 */ }
            }
        }
    }
}
