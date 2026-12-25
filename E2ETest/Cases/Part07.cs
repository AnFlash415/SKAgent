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

// 离线用例：测试 3.129 – 3.147（由原 Program.cs 顶层语句原样搬入，执行顺序见 Program.cs）。
partial class Program
{
    static async Task Part07(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 【测试 3.129】退出码语义化：筛选/比较类命令的退出码 1 是结果不是失败
        // 背景：真实会话里 `tasklist | findstr /i "python train"` 返回「退出码: 1 / （无输出）」，
        // 被记成工具失败——终端打 ✘、/stats 失败率虚高、还给模型塞了一条无关的失败建议。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.129】退出码语义化：findstr/grep 无匹配、diff/fc 有差异不算失败");
        {
            const string noOutput129 = "退出码: 1\n（无输出）\n";
            const string withStdout129 = "退出码: 1\n标准输出:\n< lines differ >\n";

            // ① 筛选类命令没匹配到 → 不是失败（含带路径的 findstr.exe 与管道）
            var okFilter129 =
                !ToolFailure.IsFailure("run_command", noOutput129, "tasklist | findstr /i \"python train\"")
                && !ToolFailure.IsFailure("run_command", noOutput129, "grep -n needle src/a.cs")
                && !ToolFailure.IsFailure("run_command", noOutput129, "rg needle --glob *.cs")
                && !ToolFailure.IsFailure("run_command", noOutput129, "dir /b /s docs | findstr /i train")
                && !ToolFailure.IsFailure("run_command", noOutput129, "\"C:\\Windows\\System32\\findstr.exe\" /i x y");
            Console.WriteLine($"  筛选类无匹配不算失败: {(okFilter129 ? "OK" : "FAIL")}");

            // ② 保守：退出码 2 / 非筛选命令 / 串联命令 / 有 stderr / 缺命令文本 仍然算失败
            var okConservative129 =
                ToolFailure.IsFailure("run_command", "退出码: 2\n（无输出）\n", "findstr /i x y")
                && ToolFailure.IsFailure("run_command", noOutput129, "python train.py")
                && ToolFailure.IsFailure("run_command", "退出码: 1\n错误输出:\nboom\n", "findstr /i x y")
                && ToolFailure.IsFailure("run_command", noOutput129, "foo && findstr /i x y")
                && ToolFailure.IsFailure("run_command", noOutput129, "foo || findstr /i x y")
                && ToolFailure.IsFailure("run_command", noOutput129, null)
                && ToolFailure.IsFailure("run_tool", "工具: demo\n退出码: 1\n（无输出）\n", "findstr /i x y");
            Console.WriteLine($"  真出错/串联/缺命令仍算失败: {(okConservative129 ? "OK" : "FAIL")}");

            // ③ 比较类命令：有差异（stdout 有内容）不算失败；退出码 2 才算失败
            var okDiff129 =
                !ToolFailure.IsFailure("run_command", withStdout129, "diff a.txt b.txt")
                && !ToolFailure.IsFailure("run_command", withStdout129, "fc a.txt b.txt")
                && ToolFailure.IsFailure("run_command", "退出码: 2\n错误输出:\ncan't open\n", "diff a b")
                && ToolFailure.IsFailure("run_command", noOutput129, "diff a.txt b.txt");
            Console.WriteLine($"  比较类有差异不算失败: {(okDiff129 ? "OK" : "FAIL")}");

            // ④ 引号里的竖线属于参数内容（findstr /i "a|b" 仍是筛选命令，不是管道）
            var okQuotedPipe129 = !ToolFailure.IsFailure("run_command", noOutput129, "findstr /i \"python|train\"");
            Console.WriteLine($"  引号内竖线不切管道: {(okQuotedPipe129 ? "OK" : "FAIL")}");

            // ⑤ CommandOf 只认 run_command（大小写不敏感、Plugin. 前缀可带），call 重载与字符串重载同判定
            var args129 = new ToolArguments { ["command"] = "tasklist | findstr /i x" };
            var okCommandOf129 =
                ToolFailure.CommandOf("run_command", args129) == "tasklist | findstr /i x"
                && ToolFailure.CommandOf("Plugin.Run_Command", args129) == "tasklist | findstr /i x"
                && ToolFailure.CommandOf("read_file", args129) is null
                && ToolFailure.CommandOf("run_command", null) is null;
            var call129 = new FunctionCallContent("run_command", "CommandPlugin", null, args129);
            var okCallOverload129 = !ToolFailure.IsFailure(call129, noOutput129);
            Console.WriteLine($"  CommandOf 只取 run_command: {(okCommandOf129 ? "OK" : "FAIL")}");
            Console.WriteLine($"  call 重载同判定: {(okCallOverload129 ? "OK" : "FAIL")}");

            var okExitSemantics129 = okFilter129 && okConservative129 && okDiff129 && okQuotedPipe129
                && okCommandOf129 && okCallOverload129;
            Console.WriteLine($"  【测试 3.129】{(okExitSemantics129 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 【测试 3.130】工具名容错（ToolNameResolver）
        // 背景：真实会话里模型把插件名写错——`CommandPlugin.read_file`、`CommandPlugin.grep`、
        // `CommandPlugin.edit_file`、`CommandPlugin.write_file`、`FileSystemPlugin.run_command`——
        // 函数本身存在、只是挂在别的插件下。工具表不会自己回退，直接抛
        // 「工具表里没有这个插件/函数：…」，
        // 这次调用白丢，模型还得再跑一轮重发，白烧一步与一段上下文。
        // -----------------------------------------------------------------
        Console.WriteLine("【测试 3.130】工具名容错：插件名写错按唯一同名函数改挂/歧义与不存在不猜");
        {
            var catalog130 = new (string Plugin, string Function)[]
            {
                ("FileSystemPlugin", "read_file"),
                ("FileSystemPlugin", "write_file"),
                ("CommandPlugin", "run_command"),
                ("KnowledgePlugin", "read_knowledge"),
            };
            var args130 = new ToolArguments { ["path"] = "a.txt" };
            var brokenCall130 = new FunctionCallContent("read_file", "CommandPlugin", "call-1", args130);

            // ① 插件名写错、函数名全局唯一 → 改挂到正确插件，保留 Id 与 Arguments（结果才能按 CallId 配对）
            var repaired130 = ToolNameResolver.Resolve("CommandPlugin", "read_file", catalog130);
            var fixedCall130 = ToolNameResolver.Apply(brokenCall130, repaired130);
            var okRepair130 =
                repaired130.Kind == ToolNameResolver.Kind.Repaired
                && repaired130.CanInvoke
                && repaired130.Plugin == "FileSystemPlugin"
                && repaired130.Function == "read_file"
                && fixedCall130.PluginName == "FileSystemPlugin"
                && fixedCall130.FunctionName == "read_file"
                && fixedCall130.Id == "call-1"
                && ReferenceEquals(fixedCall130.Arguments, args130)
                && !ReferenceEquals(fixedCall130, brokenCall130)
                && ToolNameResolver.RepairNotice("CommandPlugin", "read_file", repaired130)
                    == "工具名纠正: CommandPlugin.read_file → FileSystemPlugin.read_file";
            Console.WriteLine($"  插件名写错按唯一函数改挂: {(okRepair130 ? "OK" : "FAIL")}");

            // ② 原名命中（大小写不敏感）→ 用清单里的规范写法；已经规范时 Apply 不新建对象
            var unchanged130 = ToolNameResolver.Resolve("filesystemplugin", "READ_FILE", catalog130);
            var goodCall130 = new FunctionCallContent("read_file", "FileSystemPlugin", "call-1", args130);
            var lowerCall130 = new FunctionCallContent("READ_FILE", "filesystemplugin", null, null);
            var canonicalCall130 = ToolNameResolver.Apply(lowerCall130, unchanged130);
            var okCanonical130 =
                unchanged130.Kind == ToolNameResolver.Kind.Unchanged
                && unchanged130.Plugin == "FileSystemPlugin"
                && unchanged130.Function == "read_file"
                && ReferenceEquals(ToolNameResolver.Apply(goodCall130, unchanged130), goodCall130)
                && canonicalCall130.PluginName == "FileSystemPlugin"
                && canonicalCall130.FunctionName == "read_file";
            Console.WriteLine($"  规范大小写回填: {(okCanonical130 ? "OK" : "FAIL")}");

            // ③ 模型把「插件.函数」整个塞进函数名（PluginName 为空）→ 拆开并按原名命中
            var dotted130 = ToolNameResolver.Resolve(null, "CommandPlugin.run_command", catalog130);
            var okDotted130 =
                dotted130.Kind == ToolNameResolver.Kind.Unchanged
                && dotted130.Plugin == "CommandPlugin"
                && dotted130.Function == "run_command";
            Console.WriteLine($"  函数名里带插件前缀: {(okDotted130 ? "OK" : "FAIL")}");

            // ④ 只给函数名且全局唯一 → Unchanged，不必改写插件（SK 本就能按函数名解析）
            var bare130 = ToolNameResolver.Resolve(null, "read_knowledge", catalog130);
            var okBare130 =
                bare130.Kind == ToolNameResolver.Kind.Unchanged
                && bare130.Plugin is null
                && bare130.Function == "read_knowledge";
            Console.WriteLine($"  只给唯一函数名不改写: {(okBare130 ? "OK" : "FAIL")}");

            // ⑤ 同名函数在多个插件 → 不猜，给出排序后的候选；Apply 原样返回
            var ambiguousCatalog130 = new (string Plugin, string Function)[]
            {
                ("ZetaPlugin", "read_file"),
                ("AlphaPlugin", "read_file"),
            };
            var ambiguous130 = ToolNameResolver.Resolve("WrongPlugin", "read_file", ambiguousCatalog130);
            var ambiguousText130 = ToolNameResolver.Describe(ambiguous130);
            var okAmbiguous130 =
                ambiguous130.Kind == ToolNameResolver.Kind.Ambiguous
                && !ambiguous130.CanInvoke
                && ambiguous130.Candidates.SequenceEqual(new[] { "AlphaPlugin.read_file", "ZetaPlugin.read_file" })
                && ReferenceEquals(ToolNameResolver.Apply(brokenCall130, ambiguous130), brokenCall130)
                && ToolNameResolver.RepairNotice("WrongPlugin", "read_file", ambiguous130) is null
                && ambiguousText130.Contains("工具名有歧义", StringComparison.Ordinal)
                && ambiguousText130.Contains("AlphaPlugin.read_file", StringComparison.Ordinal)
                && ambiguousText130.Contains("ZetaPlugin.read_file", StringComparison.Ordinal);
            Console.WriteLine($"  同名多插件不猜并给候选: {(okAmbiguous130 ? "OK" : "FAIL")}");

            // ⑥ 全都没有 → Missing；提示给相近工具或总数，**不把几十个函数名全倒进上下文**
            var missing130 = ToolNameResolver.Resolve("CommandPlugin", "no_such_tool", catalog130);
            var missingText130 = ToolNameResolver.Describe(
                missing130, ToolNameResolver.FunctionNames(catalog130));
            var okMissing130 =
                missing130.Kind == ToolNameResolver.Kind.Missing
                && !missing130.CanInvoke
                && missingText130.StartsWith("工具不存在: CommandPlugin.no_such_tool。", StringComparison.Ordinal)
                && missingText130.Contains("4 个可用工具", StringComparison.Ordinal)
                && !missingText130.Contains("read_knowledge", StringComparison.Ordinal);
            Console.WriteLine($"  不存在给可读提示不刷屏: {(okMissing130 ? "OK" : "FAIL")}");

            // ⑦ 函数名为空 → Missing；FunctionNames 去重排序（大小写不敏感）
            var empty130 = ToolNameResolver.Resolve("CommandPlugin", "  ", catalog130);
            var dupNames130 = ToolNameResolver.FunctionNames(new[]
            {
                ("B", "zeta"), ("A", "alpha"), ("C", "Alpha"),
            });
            var okNames130 =
                empty130.Kind == ToolNameResolver.Kind.Missing
                && dupNames130.SequenceEqual(new[] { "alpha", "zeta" });
            Console.WriteLine($"  空函数名与清单去重排序: {(okNames130 ? "OK" : "FAIL")}");

            // ⑧ 这两类文案要算工具失败（否则 /stats、重复失败护栏、isError 都漏掉）
            var okFailure130 =
                ToolFailure.IsFailure("read_file", missingText130)
                && ToolFailure.IsFailure("read_file", ambiguousText130);
            Console.WriteLine($"  解析失败计入 isError: {(okFailure130 ? "OK" : "FAIL")}");

            // ⑨ 会话落盘用「解析后」的插件名：只写函数名时按清单反查唯一归属，
            //    同名多插件/未知函数留空（宁可空也不写一个可能错的），已给插件名则原样保留
            var okPersisted130 =
                ToolNameResolver.PersistedPluginName("  CommandPlugin ", "run_command", catalog130) == "CommandPlugin"
                && ToolNameResolver.PersistedPluginName(null, "read_file", catalog130) == "FileSystemPlugin"
                && ToolNameResolver.PersistedPluginName("", "CommandPlugin.run_command", catalog130) == "CommandPlugin"
                && ToolNameResolver.PersistedPluginName(null, "read_file", ambiguousCatalog130) == ""
                && ToolNameResolver.PersistedPluginName(null, "no_such_tool", catalog130) == ""
                && ToolNameResolver.PersistedPluginName(null, "  ", catalog130) == "";
            Console.WriteLine($"  会话落盘用解析后插件名: {(okPersisted130 ? "OK" : "FAIL")}");

            var okNameResolver130 = okRepair130 && okCanonical130 && okDotted130 && okBare130
                && okAmbiguous130 && okMissing130 && okNames130 && okFailure130 && okPersisted130;
            Console.WriteLine($"  【测试 3.130】{(okNameResolver130 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.132 越界路径会话级授权（PathAccessPolicy + FileSystemPlugin 动态扩边界）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.132】越界路径会话级授权（PathAccessPolicy / FileSystemPlugin）");

            // ① 配置解析：空/无法识别回落 ask（安全默认）；auto/deny 接受常见别名
            var okParse132 = PathAccessPolicy.Parse(null) == PathAccessMode.Ask
                && PathAccessPolicy.Parse("   ") == PathAccessMode.Ask
                && PathAccessPolicy.Parse("ask") == PathAccessMode.Ask
                && PathAccessPolicy.Parse("AUTO") == PathAccessMode.Auto
                && PathAccessPolicy.Parse("grant") == PathAccessMode.Auto
                && PathAccessPolicy.Parse("off") == PathAccessMode.Deny
                && PathAccessPolicy.Parse("whatever") == PathAccessMode.Ask;
            Console.WriteLine($"  模式解析: {(okParse132 ? "OK" : "FAIL")}");

            // ② 决策矩阵：非交互环境永不 Ask（管道/CI 里没人能确认，问了只会挂起）
            var okDecide132 = PathAccessPolicy.Decide(PathAccessMode.Auto, true) == PathAccessDecision.Grant
                && PathAccessPolicy.Decide(PathAccessMode.Auto, false) == PathAccessDecision.Grant
                && PathAccessPolicy.Decide(PathAccessMode.Ask, true) == PathAccessDecision.Ask
                && PathAccessPolicy.Decide(PathAccessMode.Ask, false) == PathAccessDecision.Refuse
                && PathAccessPolicy.Decide(PathAccessMode.Deny, true) == PathAccessDecision.Refuse
                && PathAccessPolicy.Decide(PathAccessMode.Deny, false) == PathAccessDecision.Refuse;
            Console.WriteLine($"  决策矩阵: {(okDecide132 ? "OK" : "FAIL")}");

            var root132 = Path.Combine(Path.GetTempPath(), "skagent-pathaccess-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var base132 = Path.Combine(root132, "base");
                var outside132 = Path.Combine(root132, "outside");
                Directory.CreateDirectory(base132);
                Directory.CreateDirectory(outside132);
                File.WriteAllText(Path.Combine(base132, "inner.txt"), "inner");
                var outsideFile132 = Path.Combine(outside132, "note.txt");
                File.WriteAllText(outsideFile132, "outer");

                // ③ 授权目录候选：文件→所在目录、目录→自身、不存在→最近存在的上级；盘符根永不授权
                var nonexistentDeep132 = Path.Combine(
                    Path.GetPathRoot(Path.GetFullPath(root132))!, "skagent-nonexistent-" + Guid.NewGuid().ToString("N")[..6], "a.txt");
                var okCandidate132 =
                    string.Equals(FileSystemPlugin.CandidateRoot(outsideFile132), Path.GetFullPath(outside132), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(FileSystemPlugin.CandidateRoot(outside132), Path.GetFullPath(outside132), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(FileSystemPlugin.CandidateRoot(Path.Combine(outside132, "new", "deep.txt")), Path.GetFullPath(outside132), StringComparison.OrdinalIgnoreCase)
                    && FileSystemPlugin.CandidateRoot(nonexistentDeep132) is { } driveRoot132
                    && FileSystemPlugin.IsFileSystemRoot(driveRoot132)
                    && !FileSystemPlugin.IsFileSystemRoot(Path.GetFullPath(outside132));
                Console.WriteLine($"  授权目录候选: {(okCandidate132 ? "OK" : "FAIL")}");

                // ④ deny：越界照样拒绝，边界文案明确「不要用 shell 绕过」
                var pluginDeny132 = new FileSystemPlugin(base132, approveChanges: false, pathAccess: PathAccessMode.Deny);
                var denied132 = "";
                try { pluginDeny132.ReadFile(outsideFile132); }
                catch (UnauthorizedAccessException ex) { denied132 = ex.Message; }
                var okDeny132 = denied132.Contains("禁止访问可访问目录之外的路径", StringComparison.Ordinal)
                    && denied132.Contains(PathAccessPolicy.NoShellWorkaroundNote, StringComparison.Ordinal)
                    && pluginDeny132.Roots.Count == 1
                    && ToolFailure.IsFailure("read_file", denied132)
                    && FileSystemPlugin.BuildBoundaryMessage(@"E:\x", [@"E:\p"], null, null, "用户已拒绝授权该目录，本次会话不再询问。")
                        .Contains("用户已拒绝授权该目录", StringComparison.Ordinal);
                Console.WriteLine($"  deny 模式不扩边界: {(okDeny132 ? "OK" : "FAIL")}");

                // ⑤ auto：越界读取直接成功，目录进入可访问范围并通知宿主
                var pluginAuto132 = new FileSystemPlugin(base132, approveChanges: false, pathAccess: PathAccessMode.Auto);
                var grantedDir132 = "";
                pluginAuto132.RootGranted += d => grantedDir132 = d;
                var content132 = pluginAuto132.ReadFile(outsideFile132);
                var okGrant132 = content132 == "outer"
                    && pluginAuto132.Roots.Count == 2
                    && pluginAuto132.Roots.Any(r => string.Equals(r, Path.GetFullPath(outside132), StringComparison.OrdinalIgnoreCase))
                    && string.Equals(grantedDir132, Path.GetFullPath(outside132), StringComparison.OrdinalIgnoreCase);
                Console.WriteLine($"  auto 模式动态扩边界: {(okGrant132 ? "OK" : "FAIL")}");

                // ⑥ 授权后基础目录的相对路径照常工作（原有解析口径没被打乱）
                var okBaseStill132 = pluginAuto132.ReadFile("inner.txt") == "inner";
                Console.WriteLine($"  基础目录相对路径不受影响: {(okBaseStill132 ? "OK" : "FAIL")}");

                // ⑦ 运行时切换 PathAccess 等价于 /bypass：deny 时拒绝，切成 auto 后直接授权、不再弹窗，
                //    切回原值后属性精确还原（回归：--dangerously-skip-permissions 仍为项目外文件询问）
                var pluginSwitch132 = new FileSystemPlugin(base132, approveChanges: false, pathAccess: PathAccessMode.Deny);
                var switchDenied132 = "";
                try { pluginSwitch132.ReadFile(outsideFile132); }
                catch (UnauthorizedAccessException ex) { switchDenied132 = ex.Message; }
                pluginSwitch132.PathAccess = PathAccessMode.Auto;
                var switchContent132 = pluginSwitch132.ReadFile(outsideFile132);
                var switchRoots132 = pluginSwitch132.Roots.Count;
                pluginSwitch132.PathAccess = PathAccessMode.Deny;
                var okSwitch132 = switchDenied132.Contains("禁止访问可访问目录之外的路径", StringComparison.Ordinal)
                    && switchContent132 == "outer"
                    && switchRoots132 == 2
                    && pluginSwitch132.PathAccess == PathAccessMode.Deny;
                Console.WriteLine($"  运行时切换 PathAccess（/bypass）: {(okSwitch132 ? "OK" : "FAIL")}");

                var okPathAccess132 = okParse132 && okDecide132 && okCandidate132 && okDeny132
                    && okGrant132 && okBaseStill132 && okSwitch132;
                Console.WriteLine($"  【测试 3.132】{(okPathAccess132 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(root132, recursive: true); } catch { /* 清理失败不影响测试结果 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.133 「命令不存在」建议按实际缺失命令精确化（FailureHint）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.133】命令不存在的建议精确化（按缺失命令给替代，而不是一律说 Python）");

            // ① 三种「命令不存在」文案都能取出命令名
            var cmdZh = "退出码: 1\r\n错误输出:\n'adb' 不是内部或外部命令，也不是可运行的程序";
            var cmdEn = "'foo' is not recognized as an internal or external command,\r\noperable program or batch file.";
            var psZh = "Select-Object : 无法将“Select-Object”项识别为 cmdlet、函数、脚本文件或可运行程序的名称。";
            var psEn = "The term 'adb' is not recognized as the name of a cmdlet, function, script file, or operable program.";
            var okExtract133 = FailureHint.MissingCommand(cmdZh) == "adb"
                && FailureHint.MissingCommand(cmdEn) == "foo"
                && FailureHint.MissingCommand(psZh) == "Select-Object"
                && FailureHint.MissingCommand(psEn) == "adb"
                && FailureHint.MissingCommand("退出码: 0\n标准输出: hello") is null;
            Console.WriteLine($"  命令名提取: {(okExtract133 ? "OK" : "FAIL")}");

            // ② 按命令给替代：adb 指 Android SDK、python 指 py -3、sed 指专用工具、未知命令指 where
            var adbAdvice133 = FailureHint.For(cmdZh) ?? "";
            var pyAdvice133 = FailureHint.For("退出码: 1\n错误输出:\n'python' 不是内部或外部命令") ?? "";
            var sedAdvice133 = FailureHint.For("退出码: 1\n错误输出:\n'sed' 不是内部或外部命令") ?? "";
            var fooAdvice133 = FailureHint.For(cmdEn) ?? "";
            var okAdvice133 = adbAdvice133.Contains("platform-tools", StringComparison.Ordinal)
                && adbAdvice133.Contains("完整路径", StringComparison.Ordinal)
                && pyAdvice133.Contains("py -3", StringComparison.Ordinal)
                && !pyAdvice133.Contains("platform-tools", StringComparison.Ordinal)
                && sedAdvice133.Contains("read_file", StringComparison.Ordinal)
                && sedAdvice133.Contains("Unix", StringComparison.Ordinal)
                && !sedAdvice133.Contains("py -3", StringComparison.Ordinal)
                && fooAdvice133.Contains("where foo", StringComparison.Ordinal);
            Console.WriteLine($"  按命令给替代: {(okAdvice133 ? "OK" : "FAIL")}");

            // ③ findstr 超长行、PowerShell 找不到路径各有专门建议
            var findstr133 = FailureHint.For("退出码: 1\n错误输出:\nFINDSTR: 行 1 太长。") ?? "";
            var selPath133 = FailureHint.For("退出码: 1\n错误输出:\nSelect-String : 找不到路径“C:\\a\\b.dart”，因为该路径不存在。") ?? "";
            var okSpecific133 = findstr133.Contains("glob", StringComparison.Ordinal)
                && findstr133.Contains("grep", StringComparison.Ordinal)
                && selPath133.Contains("glob", StringComparison.Ordinal)
                && selPath133.Contains("不要照着猜的路径", StringComparison.Ordinal);
            Console.WriteLine($"  专门建议: {(okSpecific133 ? "OK" : "FAIL")}");

            // ④ 只给一条（建议里不会再叠一条通用建议），且正常输出不误报
            var okSingle133 = adbAdvice133.IndexOf("建议", StringComparison.Ordinal) < 0
                && FailureHint.For("退出码: 0\r\n标准输出:\nwhere adb → D:\\SDK\\platform-tools\\adb.exe") is null;
            Console.WriteLine($"  一次一条且不误报: {(okSingle133 ? "OK" : "FAIL")}");

            // ⑤ 环境变量写法（%ADB% / $env:ADB）与盘符/路径片段（C: / C:\Program）：
            //    不能再给「where %ADB%」「where C:」这种误导建议（实测会话里正是这么绕圈子的）。
            var envAdvice133 = FailureHint.For("退出码: 1\n错误输出:\n'%ADB%' 不是内部或外部命令，也不是可运行的程序") ?? "";
            var psEnvAdvice133 = FailureHint.For("退出码: 1\n错误输出:\n'$env:ADB' 不是内部或外部命令") ?? "";
            var driveAdvice133 = FailureHint.For("退出码: 1\n错误输出:\n'C:' 不是内部或外部命令") ?? "";
            var pathFragAdvice133 = FailureHint.For("退出码: 1\n错误输出:\n'C:\\Program' 不是内部或外部命令") ?? "";
            var okSpecial133 = envAdvice133.Contains("环境变量", StringComparison.Ordinal)
                && envAdvice133.Contains("ADB", StringComparison.Ordinal)
                && !envAdvice133.Contains("where %ADB%", StringComparison.Ordinal)
                && psEnvAdvice133.Contains("环境变量", StringComparison.Ordinal)
                && driveAdvice133.Contains("路径/盘符片段", StringComparison.Ordinal)
                && !driveAdvice133.Contains("where C:", StringComparison.Ordinal)
                && pathFragAdvice133.Contains("双引号", StringComparison.Ordinal)
                && pathFragAdvice133.Contains("workdir", StringComparison.Ordinal);
            Console.WriteLine($"  环境变量与路径片段: {(okSpecial133 ? "OK" : "FAIL")}");

            var okFailureHint133 = okExtract133 && okAdvice133 && okSpecific133 && okSingle133 && okSpecial133;
            Console.WriteLine($"  【测试 3.133】{(okFailureHint133 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.134 http_get/http_post 响应体上限与分页续读（WebPlugin.SliceBody）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.134】http_get/http_post 响应体上限（默认 10000，落在工具结果预算内）与 offset 续读");

            // ① 短响应原样返回，不加提示
            var short134 = new string('a', 500);
            var rShort134 = WebPlugin.SliceBody(short134, 0, WebPlugin.DefaultBodyChars);
            var okShort134 = rShort134 == short134 && !rShort134.Contains("响应共");

            // ② 超长响应默认只给前 10000，并给出总长度与下一个 offset；
            //    默认切片必须**整体落在工具结果预算内**——否则上下文预算会把中间再截一次，
            //    「第 0–10000 字符」的提示与实际看到的字符就会对不上（续读会跳段）。
            var long134 = new string('b', 30000);
            var rLong134 = WebPlugin.SliceBody(long134, 0, WebPlugin.DefaultBodyChars);
            var okLong134 = rLong134.StartsWith(new string('b', 10000), StringComparison.Ordinal)
                && rLong134.Contains("响应共 30000 字符")
                && rLong134.Contains("本次返回第 0–10000 字符")
                && rLong134.Contains("offset=10000")
                && rLong134.Contains("不要对同一 URL 重复整篇请求")
                && rLong134.Length < 11000
                && WebPlugin.DefaultBodyChars < ToolResultBudget.DefaultMaxChars
                && !ToolResultBudget.Apply(rLong134).Truncated;

            // ③ 用 offset 续读到末尾：返回剩余字符，并标注已到末尾
            var rTail134 = WebPlugin.SliceBody(long134, 20000, WebPlugin.DefaultBodyChars);
            var okTail134 = rTail134.StartsWith(new string('b', 10000), StringComparison.Ordinal)
                && rTail134.Contains("本次返回第 20000–30000 字符")
                && rTail134.Contains("已到末尾")
                && !rTail134.Contains("offset=30000");

            // ④ offset 越界：空内容 + 说明；maxChars 过小被夹到 1000、过大被夹到 50000
            var rOver134 = WebPlugin.SliceBody(short134, 9999, WebPlugin.DefaultBodyChars);
            var rClampLow134 = WebPlugin.SliceBody(long134, 0, 10);
            var rClampHigh134 = WebPlugin.SliceBody(new string('c', 60000), 0, 999999);
            var okBounds134 = rOver134.Contains("已超过响应长度 500")
                && rClampLow134.StartsWith(new string('b', 1000), StringComparison.Ordinal)
                && rClampHigh134.StartsWith(new string('c', WebPlugin.MaxBodyChars), StringComparison.Ordinal)
                && rClampHigh134.Contains("offset=50000");

            // ⑤ 下载超限标记与截断提示并存
            var rOverflow134 = WebPlugin.SliceBody(long134, 0, WebPlugin.DefaultBodyChars, downloadOverflow: true);
            var okOverflow134 = rOverflow134.Contains("4MB 下载上限") && rOverflow134.Contains("offset=10000");

            Console.WriteLine($"  短响应原样: {(okShort134 ? "OK" : "FAIL")}");
            Console.WriteLine($"  默认截断与续读提示: {(okLong134 ? "OK" : "FAIL")}");
            Console.WriteLine($"  offset 续读到末尾: {(okTail134 ? "OK" : "FAIL")}");
            Console.WriteLine($"  越界与参数夹取: {(okBounds134 ? "OK" : "FAIL")}");
            Console.WriteLine($"  下载超限标记: {(okOverflow134 ? "OK" : "FAIL")}");

            var okSlice134 = okShort134 && okLong134 && okTail134 && okBounds134 && okOverflow134;
            Console.WriteLine($"  【测试 3.134】{(okSlice134 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.135 run_command 的 workdir 参数（不再靠命令前拼 cd 切目录）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.135】run_command 工作目录参数 workdir（绝对/相对/不存在/不是目录/真实切换）");

            var wdRoot135 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Workdir");
            var wdSub135 = Path.Combine(wdRoot135, "sub dir");
            var wdFile135 = Path.Combine(wdRoot135, "a.txt");
            try
            {
                Directory.CreateDirectory(wdSub135);
                File.WriteAllText(wdFile135, "x");

                var wdCmd135 = new CommandPlugin(wdRoot135, wdRoot135);

                // ① 留空（null / 空白）= 项目根
                var okDefault135 = wdCmd135.TryResolveWorkdir(null, out var d0, out var e0)
                    && d0 == Path.GetFullPath(wdRoot135) && e0.Length == 0
                    && wdCmd135.TryResolveWorkdir("   ", out var d0b, out _)
                    && d0b == Path.GetFullPath(wdRoot135);

                // ② 绝对路径原样、相对路径按项目根拼接
                var okAbs135 = wdCmd135.TryResolveWorkdir(wdSub135, out var d1, out _)
                    && string.Equals(d1, Path.GetFullPath(wdSub135), StringComparison.OrdinalIgnoreCase);
                var okRel135 = wdCmd135.TryResolveWorkdir("sub dir", out var d2, out _)
                    && string.Equals(d2, Path.GetFullPath(wdSub135), StringComparison.OrdinalIgnoreCase);

                // ③ 不存在 / 不是目录 → 可读错误，且失败时不改默认目录
                var missing135 = Path.GetFullPath(Path.Combine(wdRoot135, "no-such-dir"));
                var okMissing135 = !wdCmd135.TryResolveWorkdir("no-such-dir", out var d3, out var e3)
                    && d3 == Path.GetFullPath(wdRoot135)
                    && e3.Contains("工作目录不存在", StringComparison.Ordinal)
                    && e3.Contains(missing135, StringComparison.OrdinalIgnoreCase);
                var okFile135 = !wdCmd135.TryResolveWorkdir(wdFile135, out _, out var e4)
                    && e4.Contains("工作目录不是目录", StringComparison.Ordinal);

                // ④ 真实执行：workdir 生效（当前目录命令的输出就是该目录），路径错误时直接返回错误不执行
                var probe135 = OperatingSystem.IsWindows() ? "cd" : "pwd";
                var real135 = await wdCmd135.RunCommandAsync(probe135, 15000, workdir: "sub dir");
                var okReal135 = real135.Contains("退出码: 0", StringComparison.Ordinal)
                    && real135.Contains(Path.GetFullPath(wdSub135), StringComparison.OrdinalIgnoreCase);
                var badReal135 = await wdCmd135.RunCommandAsync(probe135, 15000, workdir: "no-such-dir");
                var okBadReal135 = badReal135.StartsWith("错误: 工作目录不存在", StringComparison.Ordinal)
                    && !badReal135.Contains("退出码", StringComparison.Ordinal);

                // ⑤ 调用行展示：带 workdir 时显示目录，否则不显示
                var tgtWith135 = AgentService.FormatCallTarget(new FunctionCallContent(
                    "run_command", "CommandPlugin", null,
                    new ToolArguments { ["command"] = "dir", ["workdir"] = "sub dir" }));
                var tgtWithout135 = AgentService.FormatCallTarget(new FunctionCallContent(
                    "run_command", "CommandPlugin", null,
                    new ToolArguments { ["command"] = "dir" }));
                var okTarget135 = tgtWith135.Contains("（目录 sub dir）", StringComparison.Ordinal)
                    && !tgtWithout135.Contains("（目录", StringComparison.Ordinal);

                Console.WriteLine($"  留空用项目根: {(okDefault135 ? "OK" : "FAIL")}");
                Console.WriteLine($"  绝对路径: {(okAbs135 ? "OK" : "FAIL")}");
                Console.WriteLine($"  相对路径按项目根解析: {(okRel135 ? "OK" : "FAIL")}");
                Console.WriteLine($"  不存在/不是目录的可读错误: {(okMissing135 && okFile135 ? "OK" : "FAIL")}");
                Console.WriteLine($"  真实切换工作目录: {(okReal135 ? "OK" : "FAIL")}");
                Console.WriteLine($"  路径错误时不执行: {(okBadReal135 ? "OK" : "FAIL")}");
                Console.WriteLine($"  调用行显示目录: {(okTarget135 ? "OK" : "FAIL")}");

                var okWorkdir135 = okDefault135 && okAbs135 && okRel135 && okMissing135
                    && okFile135 && okReal135 && okBadReal135 && okTarget135;
                Console.WriteLine($"  【测试 3.135】{(okWorkdir135 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(wdRoot135, recursive: true); } catch { /* 清理失败不影响测试结果 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.136 run_command 专用工具重定向（文件操作 / 空转等待）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.136】run_command 专用工具重定向（文件读写/复制/删除/空转等待）");

            // ① 放行：脚本执行/管道过滤器/echo/非构建子命令一律不拦
            var okAllow136 =
                CommandRedirect.TryRedirect("git status") is null
                && CommandRedirect.TryRedirect("echo hello") is null
                && CommandRedirect.TryRedirect("python -c \"print(1)\"") is null
                && CommandRedirect.TryRedirect("powershell -NoProfile -File setup.ps1") is null
                && CommandRedirect.TryRedirect("cmd /c \"build.bat\"") is null
                // 管道里的 findstr 是过滤器，不是「该用 grep 的搜索命令」
                && CommandRedirect.TryRedirect("tasklist | findstr /i \"python train\"") is null
                // 递归删除交给命令护栏（高危），不在这里拦
                && CommandRedirect.TryRedirect("del /s /q build") is null
                // 构建系统的非构建子命令放行：依赖安装 / 运行 / 托管 / 打包流程，误拦代价比多跑一条更高
                && CommandRedirect.TryRedirect("dotnet restore") is null
                && CommandRedirect.TryRedirect("dotnet run") is null
                && CommandRedirect.TryRedirect("npm install") is null
                && CommandRedirect.TryRedirect("npm run dev") is null
                && CommandRedirect.TryRedirect("cargo run") is null
                && CommandRedirect.TryRedirect("go run .") is null
                && CommandRedirect.TryRedirect("flutter pub get") is null
                && CommandRedirect.TryRedirect("") is null;

            // ①b 构建/测试类改走 run_build / run_tests / run_lint（独立预算，不占工具步数）
            //     PCM-B：实测两次 dotnet build 都走 run_command+wait_command，30 步验证预算一步没动。
            var buildDotnet136 = CommandRedirect.TryRedirect("dotnet build -c Release") ?? "";
            var buildFlutter136 = CommandRedirect.TryRedirect("flutter build apk --debug") ?? "";
            var buildNpm136 = CommandRedirect.TryRedirect("npm run build") ?? "";
            var buildPiped136 = CommandRedirect.TryRedirect("flutter build apk 2>&1 | head -40") ?? "";
            var okBuild136 = buildDotnet136.Contains("run_build")
                && buildDotnet136.Contains(CommandRedirect.VerificationMarker)   // 文案点明「独立步数预算」
                && buildFlutter136.Contains("run_build")
                && buildFlutter136.Contains("platform=\"apk\"")
                && buildNpm136.Contains("run_build")
                && buildPiped136.Contains("run_build");

            // ② 读文件类
            var readType136 = CommandRedirect.TryRedirect("type \"E:\\data\\a.txt\"") ?? "";
            var readPs136 = CommandRedirect.TryRedirect(
                "powershell -NoProfile -Command \"Get-Content -Raw android\\app\\build.gradle\"") ?? "";
            var readSed136 = CommandRedirect.TryRedirect("sed -n \"1,20p\" a.txt") ?? "";
            var okRead136 = readType136.Contains("read_file") && readType136.Contains("错误: 未执行")
                && readType136.Contains("E:\\data\\a.txt")
                && readPs136.Contains("read_file")
                && readSed136.Contains("read_file");

            // ③ 搜索/列目录类
            var grep136 = CommandRedirect.TryRedirect("findstr /n \"minSdk\" build.gradle") ?? "";
            var dir136 = CommandRedirect.TryRedirect("dir /s /b assets") ?? "";
            var gci136 = CommandRedirect.TryRedirect(
                "powershell -Command \"Get-ChildItem -Path . -Recurse -Filter *.dart\"") ?? "";
            var okSearch136 = grep136.Contains("grep") && grep136.Contains("minSdk")
                && dir136.Contains("list_files") && dir136.Contains("glob")
                && gci136.Contains("list_files");

            // ④ 写/复制/删除类
            var write136 = CommandRedirect.TryRedirect(
                "powershell -Command \"$c = Get-Content -Raw a.txt; Set-Content a.txt -NoNewline $c\"") ?? "";
            var copy136 = CommandRedirect.TryRedirect("copy /y \"a.onnx\" \"assets\\a.onnx\"") ?? "";
            var copyPs136 = CommandRedirect.TryRedirect(
                "powershell -NoProfile -Command \"Copy-Item 'a.dart' 'b.dart' -Force\"") ?? "";
            var del136 = CommandRedirect.TryRedirect("del old.txt") ?? "";
            var okWrite136 = write136.Contains("edit_file") && write136.Contains("write_file")
                && !write136.Contains("请用 read_file，不要用 shell") // 读改写组合要提示写工具而不是只提示读
                && copy136.Contains("copy_file") && copy136.Contains("a.onnx")
                && copyPs136.Contains("copy_file")
                && del136.Contains("delete_file");

            // ⑤ 空转等待（含在跑的后台 PID 提示）
            var running136 = new List<(int Pid, string Command)> { (4242, "flutter build apk --debug") };
            var waitTimeout136 = CommandRedirect.TryRedirect("timeout /t 60 /nobreak >nul", running136) ?? "";
            var waitSleep136 = CommandRedirect.TryRedirect(
                "powershell -NoProfile -Command \"Start-Sleep -Seconds 90\"", running136) ?? "";
            var waitPing136 = CommandRedirect.TryRedirect("ping -n 30 127.0.0.1 >nul") ?? "";
            var okWait136 = waitTimeout136.Contains("wait_command") && waitTimeout136.Contains("PID 4242")
                && waitSleep136.Contains("wait_command")
                && waitPing136.Contains("wait_command")
                && waitPing136.Contains("background=true");

            // ⑥ 组合命令：cd /d X && copy ... 里第二段要被识别
            var combo136 = CommandRedirect.TryRedirect(
                "cd /d C:\\work\\demo && copy /y \"a.dart\" lib\\a.dart && type lib\\a.dart") ?? "";
            var okCombo136 = combo136.Contains("copy_file");

            // ⑦ 集成：run_command 真的不执行，正常命令照常执行
            var redirectRoot136 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Redirect");
            try
            {
                Directory.CreateDirectory(redirectRoot136);
                var probeFile136 = Path.Combine(redirectRoot136, "probe.txt");
                File.WriteAllText(probeFile136, "probe-content-136");

                var redirectCmd136 = new CommandPlugin(redirectRoot136, redirectRoot136);
                var typeRun136 = await redirectCmd136.RunCommandAsync($"type \"{probeFile136}\"", 15000);
                var waitRun136 = await redirectCmd136.RunCommandAsync("timeout /t 60 /nobreak >nul", 15000);
                var echoRun136 = await redirectCmd136.RunCommandAsync("echo redirect-ok-136", 15000);
                var okReal136 = typeRun136.StartsWith("错误: 未执行", StringComparison.Ordinal)
                    && typeRun136.Contains("read_file")
                    && !typeRun136.Contains("probe-content-136")   // 确实没执行
                    && !typeRun136.Contains("退出码")
                    && waitRun136.StartsWith("错误: 未执行", StringComparison.Ordinal)
                    && waitRun136.Contains("wait_command")
                    && echoRun136.Contains("redirect-ok-136")
                    && echoRun136.Contains("退出码: 0");
                Console.WriteLine($"  放行命令: {(okAllow136 ? "OK" : "FAIL")}");
                Console.WriteLine($"  构建/测试重定向: {(okBuild136 ? "OK" : "FAIL")}");
                Console.WriteLine($"  读文件重定向: {(okRead136 ? "OK" : "FAIL")}");
                Console.WriteLine($"  搜索/列目录重定向: {(okSearch136 ? "OK" : "FAIL")}");
                Console.WriteLine($"  写/复制/删除重定向: {(okWrite136 ? "OK" : "FAIL")}");
                Console.WriteLine($"  空转等待重定向: {(okWait136 ? "OK" : "FAIL")}");
                Console.WriteLine($"  组合命令识别: {(okCombo136 ? "OK" : "FAIL")}");
                Console.WriteLine($"  run_command 集成（拦截不执行/正常放行）: {(okReal136 ? "OK" : "FAIL")}");

                var okRedirect136 = okAllow136 && okBuild136 && okRead136 && okSearch136 && okWrite136
                    && okWait136 && okCombo136 && okReal136;
                Console.WriteLine($"  【测试 3.136】{(okRedirect136 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(redirectRoot136, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.137 copy_file（二进制安全复制 / 覆盖 / 拒绝）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.137】copy_file（二进制安全复制 / 覆盖 / 拒绝）");

            var copyRoot137 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_CopyFile_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(copyRoot137);
            try
            {
                // 二进制源：含 NUL 与非法 UTF-8 字节，验证按字节复制而不是文本重编码
                var binBytes137 = new byte[] { 0x00, 0x01, 0x02, 0xFF, 0x7F, 0x00, 0x41, 0x42, 0xE4, 0xB8, 0xAD };
                File.WriteAllBytes(Path.Combine(copyRoot137, "model.onnx"), binBytes137);
                File.WriteAllText(Path.Combine(copyRoot137, "a.txt"), "hello-137\nline2", new System.Text.UTF8Encoding(false));
                File.WriteAllText(Path.Combine(copyRoot137, "b.txt"), "old-137", new System.Text.UTF8Encoding(false));
                Directory.CreateDirectory(Path.Combine(copyRoot137, "somedir"));

                var journal137 = new FileChangeJournal();
                var fs137 = new FileSystemPlugin(copyRoot137, approveChanges: false, journal: journal137);

                // ① 新建复制：自动建父目录 + 二进制逐字节一致
                var rNew137 = fs137.CopyFile("model.onnx", "assets/models/model.onnx");
                var copiedBin137 = File.ReadAllBytes(Path.Combine(copyRoot137, "assets", "models", "model.onnx"));
                var okNew137 = rNew137.StartsWith("已复制")
                    && rNew137.Replace('\\', '/').Contains("assets/models/model.onnx")
                    && copiedBin137.SequenceEqual(binBytes137);

                // ② 覆盖复制：目标内容被替换，journal 记录「复制文件」
                var rOver137 = fs137.CopyFile("a.txt", "b.txt");
                var okOver137 = rOver137.StartsWith("已覆盖复制")
                    && File.ReadAllText(Path.Combine(copyRoot137, "b.txt")) == "hello-137\nline2"
                    && journal137.List(5).Any(x => x.Action == "复制文件");

                // ③ overwrite=false：拒绝且目标不变
                var rNoOver137 = fs137.CopyFile("a.txt", "b.txt", overwrite: false);
                var okNoOver137 = rNoOver137.StartsWith("复制未执行：") && rNoOver137.Contains("overwrite=false")
                    && File.ReadAllText(Path.Combine(copyRoot137, "b.txt")) == "hello-137\nline2";

                // ④ 源不存在 / 源是目录 / 源与目标相同 / 目标是目录
                var rMissing137 = fs137.CopyFile("missing.txt", "x.txt");
                var rDir137 = fs137.CopyFile("somedir", "x.txt");
                var rSame137 = fs137.CopyFile("a.txt", "a.txt");
                var rDstDir137 = fs137.CopyFile("a.txt", "somedir");
                var okErrors137 = rMissing137.StartsWith("路径不存在")
                    && rDir137.StartsWith("路径是目录，不能当文件用")
                    && rSame137.StartsWith("复制未执行：源与目标")
                    && rDstDir137.StartsWith("路径是目录，不能当文件用");

                // ⑤ 审批 deny：目标不创建
                var denyFs137 = new FileSystemPlugin(copyRoot137, approveChanges: true,
                    approval: new FileApprovalPolicy(askByDefault: true, FileApprovalMode.Deny));
                var rDeny137 = denyFs137.CopyFile("a.txt", "denied.txt");
                var okDeny137 = rDeny137.Contains("审批模式为 deny")
                    && !File.Exists(Path.Combine(copyRoot137, "denied.txt"));

                // ⑥ 先读后写：目标已存在但没读过 → 拒绝，内容不变
                var readFs137 = new FileSystemPlugin(copyRoot137, approveChanges: false, reads: new ReadRegistry());
                var rRead137 = readFs137.CopyFile("a.txt", "b.txt");
                var okRead137 = rRead137.StartsWith("未读取") && rRead137.Contains("b.txt")
                    && File.ReadAllText(Path.Combine(copyRoot137, "b.txt")) == "hello-137\nline2";

                // ⑦ /undo：覆盖复制还原旧内容，新建复制撤销后删除
                var undoOver137 = journal137.Undo(1);
                var okUndoOver137 = undoOver137.Undone == 1
                    && File.ReadAllText(Path.Combine(copyRoot137, "b.txt")) == "old-137";
                var undoNew137 = journal137.Undo(1);
                var okUndoNew137 = undoNew137.Undone == 1
                    && !File.Exists(Path.Combine(copyRoot137, "assets", "models", "model.onnx"));

                Console.WriteLine($"  新建复制（自动建目录/二进制一致）: {(okNew137 ? "OK" : "FAIL")}");
                Console.WriteLine($"  覆盖复制与 journal: {(okOver137 ? "OK" : "FAIL")}");
                Console.WriteLine($"  overwrite=false 拒绝: {(okNoOver137 ? "OK" : "FAIL")}");
                Console.WriteLine($"  源/目标错误提示: {(okErrors137 ? "OK" : "FAIL")}");
                Console.WriteLine($"  deny 审批拦截: {(okDeny137 ? "OK" : "FAIL")}");
                Console.WriteLine($"  先读后写校验: {(okRead137 ? "OK" : "FAIL")}");
                Console.WriteLine($"  /undo 还原: {(okUndoOver137 && okUndoNew137 ? "OK" : "FAIL")}");

                var okCopy137 = okNew137 && okOver137 && okNoOver137 && okErrors137
                    && okDeny137 && okRead137 && okUndoOver137 && okUndoNew137;
                Console.WriteLine($"  【测试 3.137】{(okCopy137 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(copyRoot137, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.138 构建系统支持 Flutter / Dart
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.138】构建系统支持 Flutter / Dart");

            var flutterRoot138 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Flutter_" + Guid.NewGuid().ToString("N")[..8]);
            var flutterApp138 = Path.Combine(flutterRoot138, "app");
            Directory.CreateDirectory(flutterApp138);
            try
            {
                File.WriteAllText(Path.Combine(flutterApp138, "pubspec.yaml"),
                    "name: demo\nenvironment:\n  sdk: ^3.5.0\n", new UTF8Encoding(false));

                // ① 三种目标都能探测到 Flutter
                var fb138 = BuildPlugin.Detect(flutterApp138, BuildPlugin.VerificationGoal.Build);
                var ft138 = BuildPlugin.Detect(flutterApp138, BuildPlugin.VerificationGoal.Test);
                var fl138 = BuildPlugin.Detect(flutterApp138, BuildPlugin.VerificationGoal.Lint);
                var okDetect138 = fb138 is { Kind: BuildPlugin.BuildKind.Flutter, Error: null }
                    && ft138 is { Kind: BuildPlugin.BuildKind.Flutter, Error: null }
                    && fl138 is { Kind: BuildPlugin.BuildKind.Flutter, Error: null }
                    && fb138.Target == "pubspec.yaml";

                // ② 平台校验：空 → apk；大小写不敏感；非法值给可读错误
                var platDefault138 = BuildPlugin.ResolveFlutterPlatform(null);
                var platUpper138 = BuildPlugin.ResolveFlutterPlatform("APK");
                var platBad138 = BuildPlugin.ResolveFlutterPlatform("desktop");
                var okPlatform138 = platDefault138 == ("apk", null)
                    && platUpper138 == ("apk", null)
                    && platBad138.Error is { } pe138 && pe138.Contains("不支持的 Flutter 构建平台") && pe138.Contains("apk");

                // ③ 命令组装：build apk --release（默认）/ build web --debug / test --name / analyze
                var project138 = fb138!;
                var isWin138 = OperatingSystem.IsWindows();
                var bp138 = BuildPlugin.BuildPlan(project138, "Release");
                var bpWeb138 = BuildPlugin.BuildPlan(project138, "Debug", "web");
                var tp138 = BuildPlugin.TestPlan(project138, "Release", "counter increments");
                var lp138 = BuildPlugin.LintPlan(project138, "Release");
                string[] Expect138(params string[] args)
                    => isWin138 ? ["/c", "flutter", .. args] : args;
                var okPlans138 = bp138.FileName == (isWin138 ? "cmd.exe" : "flutter")
                    && bp138.Arguments.SequenceEqual(Expect138("build", "apk", "--release"))
                    && bp138.Display == "flutter build apk --release"
                    && bpWeb138.Arguments.SequenceEqual(Expect138("build", "web", "--debug"))
                    && tp138.Arguments.SequenceEqual(Expect138("test", "--name", "counter increments"))
                    && tp138.Display.Contains("--name")
                    && lp138.Arguments.SequenceEqual(Expect138("analyze"));

                // ④ 工具入口：非法平台在启动进程前返回；pubspec.yaml 可作为显式目标
                var plugin138 = new BuildPlugin(flutterRoot138, flutterRoot138);
                var badPlatform138 = await plugin138.RunBuildAsync(flutterApp138, platform: "desktop");
                var fileTarget138 = await plugin138.RunBuildAsync(Path.Combine(flutterApp138, "pubspec.yaml"), platform: "desktop");
                File.WriteAllText(Path.Combine(flutterApp138, "notes.txt"), "x");
                var notSupported138 = await plugin138.RunBuildAsync(Path.Combine(flutterApp138, "notes.txt"));
                var okEntry138 = badPlatform138.Contains("不支持的 Flutter 构建平台")
                    && fileTarget138.Contains("不支持的 Flutter 构建平台")
                    && notSupported138.Contains("不支持的目标文件") && notSupported138.Contains("pubspec.yaml");

                // ⑤ 测试汇总解析（Flutter 进度行 + [E] 失败用例）
                var flutterTests138 = BuildPlugin.ParseTestSummary("""
                    00:01 +0: loading test/widget_test.dart
                    00:02 +1 -1: test/widget_test.dart: counter increments [E]
                    00:02 +1 -1: Some tests failed.
                    """);
                var okTests138 = flutterTests138 is { Passed: 1, Failed: 1, Skipped: 0, Total: 2 }
                    && flutterTests138.Failures.Any(f => f.Contains("counter increments"));

                // ⑥ Dart analyze 诊断（error / info → file:line:col）
                var dartDiags138 = BuildPlugin.ParseDiagnostics("""
                      error • Undefined name 'x' • lib/main.dart:10:5 • undefined_identifier
                      info • Avoid print calls in production code • lib/util.dart:3:1 • avoid_print
                    """);
                var okDartDiag138 = dartDiags138.Count == 2
                    && dartDiags138.Any(d => d.Severity == "error" && d.File == "lib/main.dart" && d.Line == 10 && d.Column == 5
                        && d.Message.Contains("Undefined name") && d.Code == "undefined_identifier")
                    && dartDiags138.Any(d => d.Severity == "warning" && d.File == "lib/util.dart" && d.Line == 3);

                Console.WriteLine($"  探测与目标: {(okDetect138 ? "OK" : "FAIL")}");
                Console.WriteLine($"  平台校验: {(okPlatform138 ? "OK" : "FAIL")}");
                Console.WriteLine($"  命令组装: {(okPlans138 ? "OK" : "FAIL")}");
                Console.WriteLine($"  工具入口错误路径: {(okEntry138 ? "OK" : "FAIL")}");
                Console.WriteLine($"  测试汇总解析: {(okTests138 ? "OK" : "FAIL")}");
                Console.WriteLine($"  Dart 诊断解析: {(okDartDiag138 ? "OK" : "FAIL")}");

                var okFlutter138 = okDetect138 && okPlatform138 && okPlans138 && okEntry138 && okTests138 && okDartDiag138;
                Console.WriteLine($"  【测试 3.138】{(okFlutter138 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(flutterRoot138, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.139 无效工具参数 JSON 的可操作提示
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.139】无效工具参数 JSON 的可操作提示");

            // ① 异常识别：当前文案 / 历史英文文案 / 嵌套 InnerException / 非本类异常 / null
            var skArgsEx139 = new ToolArgumentException(ToolArgumentException.InvalidJsonMessage);
            var legacyArgsEx139 = new ToolArgumentException("Error: Function call arguments were invalid JSON.");
            var wrapped139 = new InvalidOperationException("outer", skArgsEx139);
            var okDetect139 = InvalidToolArgs.IsInvalidArguments(skArgsEx139)
                && InvalidToolArgs.IsInvalidArguments(legacyArgsEx139)
                && InvalidToolArgs.IsInvalidArguments(wrapped139)
                && !InvalidToolArgs.IsInvalidArguments(new InvalidOperationException("bad temperature"))
                && !InvalidToolArgs.IsInvalidArguments(null);

            // ② 文本识别：大小写不敏感；普通失败文案不误判
            var okText139 = InvalidToolArgs.IsInvalidArgumentsText("调用失败: " + ToolArgumentException.InvalidJsonMessage)
                && InvalidToolArgs.IsInvalidArgumentsText("调用失败: Error: Function call arguments were invalid JSON.")
                && !InvalidToolArgs.IsInvalidArgumentsText("文件不存在: a.txt")
                && !InvalidToolArgs.IsInvalidArgumentsText(null);

            // ③ 写文件类：未执行 / 不要原样重试 / 合法 JSON 转义 / 拆段写 / 局部替换
            var writeGuide139 = InvalidToolArgs.BuildGuidance("write_file");
            var okWriteGuide139 = writeGuide139.StartsWith("调用失败: ")
                && writeGuide139.Contains("未执行")
                && writeGuide139.Contains("不要原样重试")
                && writeGuide139.Contains("append_file")
                && writeGuide139.Contains("edit_file")
                && writeGuide139.Contains("\\\"")
                && writeGuide139.Contains("\\n");

            // ④ 非写文件类：给「拆成多次小调用」，不误导去 append_file（支持 Plugin.fn 写法）
            var todoGuide139 = InvalidToolArgs.BuildGuidance("TodoPlugin.todo_write");
            var okOtherGuide139 = todoGuide139.Contains("拆成多次小调用")
                && !todoGuide139.Contains("append_file");

            // ⑤ SK 把解析失败的异常挂在 FunctionCallContent.Exception 上（InvokeAsync 直接 throw），
            //    执行前就能识别，不必等异常冒泡。
            var badCall139 = new FunctionCallContent(
                "write_file", "FileSystemPlugin", "call_139", new ToolArguments())
            {
                Exception = skArgsEx139,
            };
            var okCall139 = ReferenceEquals(badCall139.Exception, skArgsEx139)
                && InvalidToolArgs.IsInvalidArguments(badCall139.Exception);

            // ⑥ 参数类型不匹配（JSON 能解析、形状不对）：实测 edit_file 把 edits 数组写成 JSON 字符串
            var typeEx139 = new InvalidOperationException(
                "字符串无法转换为类型 'System.Collections.Generic.List`1[SKAgent.Plugins.FileSystemPlugin+EditOperation]'。");
            var chainedTypeEx139 = new InvalidOperationException("outer", typeEx139);
            var okTypeDetect139 = InvalidToolArgs.IsParameterTypeMismatch(typeEx139)
                && InvalidToolArgs.IsParameterTypeMismatch(chainedTypeEx139)
                && !InvalidToolArgs.IsParameterTypeMismatch(new InvalidOperationException("bad temperature"))
                && !InvalidToolArgs.IsParameterTypeMismatch(null);

            var editTypeGuide139 = InvalidToolArgs.BuildTypeMismatchGuidance("FileSystemPlugin.edit_file", typeEx139.Message);
            var okEditTypeGuide139 = editTypeGuide139.StartsWith("调用失败: ")
                && editTypeGuide139.Contains("未执行")
                && editTypeGuide139.Contains("数组")
                && editTypeGuide139.Contains("oldText")
                && editTypeGuide139.Contains("newText");

            // ⑦ BuildFailureText 统一分派：参数类失败给指引，其它异常返回 null（调用方保留原文）
            var okDispatch139 = (InvalidToolArgs.BuildFailureText("write_file", skArgsEx139)?.Contains("append_file") ?? false)
                && (InvalidToolArgs.BuildFailureText("edit_file", typeEx139)?.Contains("oldText") ?? false)
                && InvalidToolArgs.BuildFailureText("read_file", new InvalidOperationException("权限不足")) is null;

            Console.WriteLine($"  异常识别: {(okDetect139 ? "OK" : "FAIL")}");
            Console.WriteLine($"  文本识别: {(okText139 ? "OK" : "FAIL")}");
            Console.WriteLine($"  写文件提示: {(okWriteGuide139 ? "OK" : "FAIL")}");
            Console.WriteLine($"  通用提示: {(okOtherGuide139 ? "OK" : "FAIL")}");
            Console.WriteLine($"  FunctionCallContent.Exception: {(okCall139 ? "OK" : "FAIL")}");
            Console.WriteLine($"  参数类型不匹配: {(okTypeDetect139 ? "OK" : "FAIL")}");
            Console.WriteLine($"  edit_file 类型提示: {(okEditTypeGuide139 ? "OK" : "FAIL")}");
            Console.WriteLine($"  统一分派: {(okDispatch139 ? "OK" : "FAIL")}");

            var okInvalidArgs139 = okDetect139 && okText139 && okWriteGuide139 && okOtherGuide139
                && okCall139 && okTypeDetect139 && okEditTypeGuide139 && okDispatch139;
            Console.WriteLine($"  【测试 3.139】{(okInvalidArgs139 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.140 PowerShell 管道被 cmd 拆开的提示（FailureHint.PowerShellCmdlets）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.140】PowerShell 管道引号提示（cmd 在 | 处拆命令 → 写成 .ps1 再执行）");

            // ① 实测原文：'Select-Object' 不是内部或外部命令 —— 提示必须指向 .ps1 + -File，
            //    且不能再说「where Select-Object」这种对外部命令才成立的话。
            var splitPipe140 = "退出码: 1\n错误输出:\n'Select-Object' 不是内部或外部命令，也不是可运行的程序或批处理文件。";
            var advice140 = FailureHint.For(splitPipe140) ?? "";
            var okSelect140 = advice140.Contains(".ps1", StringComparison.Ordinal)
                && advice140.Contains("powershell", StringComparison.OrdinalIgnoreCase)
                && advice140.Contains("-File", StringComparison.Ordinal)
                && advice140.Contains("管道", StringComparison.Ordinal)
                && !advice140.Contains("where Select-Object", StringComparison.OrdinalIgnoreCase);

            // ② 其它常见 cmdlet 同样命中（大小写不敏感）
            var getChild140 = FailureHint.For("退出码: 1\n错误输出:\n'get-childitem' 不是内部或外部命令") ?? "";
            var selectString140 = FailureHint.AdviceForMissing("Select-String");
            var okOtherCmdlets140 = getChild140.Contains(".ps1", StringComparison.Ordinal)
                && selectString140.Contains(".ps1", StringComparison.Ordinal)
                && selectString140.Contains("-File", StringComparison.Ordinal);

            // ③ 不误伤：普通未知命令仍走 where，Unix 工具仍走 Unix 建议，PowerShell 找不到路径仍走路径建议
            var unknown140 = FailureHint.AdviceForMissing("foobar");
            var unix140 = FailureHint.AdviceForMissing("sed");
            var path140 = FailureHint.For("退出码: 1\n错误输出:\nSelect-String : 找不到路径“C:\\a\\b.dart”，因为该路径不存在。") ?? "";
            var okNoFalse140 = unknown140.Contains("where foobar", StringComparison.Ordinal)
                && unix140.Contains("Unix", StringComparison.Ordinal)
                && !unix140.Contains(".ps1", StringComparison.Ordinal)
                && path140.Contains("glob", StringComparison.Ordinal)
                && !path140.Contains(".ps1", StringComparison.Ordinal);

            Console.WriteLine($"  Select-Object 提示: {(okSelect140 ? "OK" : "FAIL")}");
            Console.WriteLine($"  其它 cmdlet: {(okOtherCmdlets140 ? "OK" : "FAIL")}");
            Console.WriteLine($"  不误伤: {(okNoFalse140 ? "OK" : "FAIL")}");

            var okPsPipe140 = okSelect140 && okOtherCmdlets140 && okNoFalse140;
            Console.WriteLine($"  【测试 3.140】{(okPsPipe140 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.141 构建/测试独立步数预算（StepBudget.Verification*）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.141】构建/测试独立步数预算（run_build/run_tests/run_lint 不占主步数）");

            // ① 工具归类：三个验证工具（含 Plugin.fn 与大小写）算独立预算，其余不算
            var okClassify141 = StepBudget.IsVerificationTool("run_build")
                && StepBudget.IsVerificationTool("BuildPlugin.run_tests")
                && StepBudget.IsVerificationTool("RUN_LINT")
                && !StepBudget.IsVerificationTool("run_command")
                && !StepBudget.IsVerificationTool("read_file")
                && !StepBudget.IsVerificationTool("")
                && !StepBudget.IsVerificationTool(null);
            Console.WriteLine($"  工具归类: {(okClassify141 ? "OK" : "FAIL")}");

            // ② 50% / 80% 阈值与普通预算同一套算法，但文案明确是「构建/测试」
            var vHalf141 = StepBudget.VerificationWarningFor(30, 14, 15);
            var vUrgent141 = StepBudget.VerificationWarningFor(30, 23, 24);
            var vJump141 = StepBudget.VerificationWarningFor(30, 10, 25);
            var okWarn141 = vHalf141 is not null && vHalf141.Contains("15/30") && vHalf141.Contains("50%")
                && vHalf141.Contains("构建/测试") && vHalf141.Contains("收敛")
                && vUrgent141 is not null && vUrgent141.Contains("24/30") && vUrgent141.Contains("80%")
                && vUrgent141.Contains("立刻停止")
                && vJump141 is not null && vJump141.Contains("立刻停止")
                && StepBudget.VerificationWarningFor(30, 15, 16) is null   // 已跨过，不重复
                && StepBudget.VerificationWarningFor(30, 28, 30) is null   // 到上限交给耗尽分支
                && StepBudget.VerificationWarningFor(0, 0, 1) is null;
            Console.WriteLine($"  阈值与文案: {(okWarn141 ? "OK" : "FAIL")}");

            // ③ 预算用尽：只禁验证工具、允许继续改代码，并要求交付时说明未验证
            var exhausted141 = StepBudget.VerificationExhaustedMessage(30);
            var okExhausted141 = exhausted141.Contains("30 步")
                && exhausted141.Contains("run_build")
                && exhausted141.Contains("run_tests")
                && exhausted141.Contains("run_lint")
                && exhausted141.Contains("尚未通过构建验证");
            Console.WriteLine($"  用尽文案: {(okExhausted141 ? "OK" : "FAIL")}");

            // ④ 注入识别：新文案必须被 IsInjectedPrompt 认成系统注入（否则压缩会把它当成用户指令）
            var okInjected141 = AgentService.IsInjectedPrompt(StepBudget.VerificationWarningFor(30, 14, 15)!)
                && AgentService.IsInjectedPrompt(exhausted141)
                && !AgentService.IsInjectedPrompt("继续修 flutter 构建报错");
            Console.WriteLine($"  注入识别: {(okInjected141 ? "OK" : "FAIL")}");

            var okVerifyBudget141 = okClassify141 && okWarn141 && okExhausted141 && okInjected141;
            Console.WriteLine($"  【测试 3.141】{(okVerifyBudget141 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.142 压缩摘要保留构建状态（build-state）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.142】压缩摘要保留构建状态（run_build/run_tests/run_lint + 命令构建）");

            static ChatMessageContent BuildCallMsg142(string id, string fn, ToolArguments args)
            {
                var msg = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
                msg.Items.Add(new FunctionCallContent(fn, "BuildPlugin", id, args));
                return msg;
            }

            var buildHist142 = new List<ChatMessageContent>
            {
                BuildCallMsg142("b1", "run_build", new ToolArguments
                {
                    ["target"] = "flutter_app", ["platform"] = "apk", ["configuration"] = "Release",
                }),
                new FunctionResultContent(
                    new FunctionCallContent("run_build", "BuildPlugin", "b1", new ToolArguments()),
                    "构建失败（退出码 1，用时 12.3s）\n项目: flutter_app\n命令: flutter build apk --release\n" +
                    "错误 2 个、警告 0 个\n--- 错误 ---\nlib/main.dart(10,5): error: Undefined name 'x'\n" +
                    "lib/a.dart(2,1): error: Expected ';'\n完整日志: C:\\tmp\\build.log").ToChatMessage(),
                BuildCallMsg142("t1", "run_tests", new ToolArguments { ["filter"] = "smoke" }),
                new FunctionResultContent(
                    new FunctionCallContent("run_tests", "BuildPlugin", "t1", new ToolArguments()),
                    "测试通过（退出码 0，用时 3.2s）\n项目: flutter_app\n命令: flutter test --name smoke\n" +
                    "通过 10 / 失败 0 / 跳过 1（共 11）").ToChatMessage(),
                // 同一工具第二次构建（模型写成 Plugin.fn 也要认）：最新一次覆盖旧的失败
                BuildCallMsg142("b2", "BuildPlugin.run_build", new ToolArguments
                {
                    ["target"] = "flutter_app", ["configuration"] = "Release", ["script"] = "build:prod",
                }),
                new FunctionResultContent(
                    new FunctionCallContent("run_build", "BuildPlugin", "b2", new ToolArguments()),
                    "构建成功（退出码 0，用时 8.0s）\n项目: flutter_app\n命令: flutter build apk --release").ToChatMessage(),
                // 命令形式的构建（真实会话里 flutter build apk 都是 run_command 跑的）
                BuildCallMsg142("c1", "run_command", new ToolArguments { ["command"] = "flutter build apk --release" }),
                new FunctionResultContent(
                    new FunctionCallContent("run_command", "CommandPlugin", "c1", new ToolArguments()),
                    "退出码: 0\n标准输出:\nBuilt build/app/outputs/flutter-apk/app-release.apk").ToChatMessage(),
                // 普通命令不算构建状态
                BuildCallMsg142("c2", "run_command", new ToolArguments { ["command"] = "git status" }),
                new FunctionResultContent(
                    new FunctionCallContent("run_command", "CommandPlugin", "c2", new ToolArguments()),
                    "退出码: 0\n标准输出:\nOn branch main").ToChatMessage(),
            };

            // ① 收集：三个工具各一条、最新覆盖、Plugin.fn 归一、普通命令排除、失败诊断保留
            var states142 = AgentService.CollectBuildStates(buildHist142);
            var failOnly142 = AgentService.CollectBuildStates(buildHist142.Take(2).ToList());
            var okCollect142 = states142.Count == 3
                && states142.TryGetValue("run_build", out var rb142)
                && rb142.Verdict.Contains("构建成功") && !rb142.Verdict.Contains("失败")
                && rb142.Args.Contains("target=flutter_app") && rb142.Args.Contains("configuration=Release")
                // script 必须进摘要：build:prod 与 build 验的不是一回事，丢了它就等于把
                // 「真正跑过 vite build」这次结果降级成「run_build 通过」
                && rb142.Args.Contains("script=build:prod")
                && states142.TryGetValue("run_tests", out var rt142)
                && rt142.Verdict.Contains("测试通过") && rt142.Detail.Contains("通过 10 / 失败 0")
                && states142.TryGetValue("run_command", out var rc142)
                && rc142.Args.Contains("flutter build apk")
                && failOnly142["run_build"].Detail.Contains("lib/main.dart(10,5)")
                && failOnly142["run_build"].Verdict.Contains("构建失败");
            Console.WriteLine($"  收集与最新覆盖: {(okCollect142 ? "OK" : "FAIL")}");

            // ② 格式化：固定顺序、结论与参数都在；无记录返回空串
            var formatted142 = AgentService.FormatBuildStates(states142);
            var okFormat142 = formatted142.Contains("<build-state>") && formatted142.Contains("</build-state>")
                && formatted142.Contains("tool: run_build") && formatted142.Contains("tool: run_tests")
                && formatted142.Contains("tool: run_command")
                && formatted142.Contains("verdict: 构建成功")
                && !formatted142.Contains("构建失败") // 最新一次覆盖旧的失败
                && AgentService.FormatBuildStates(new Dictionary<string, AgentService.BuildStateEntry>()) == "";
            Console.WriteLine($"  格式化: {(okFormat142 ? "OK" : "FAIL")}");

            // ③ 继承与剥离：当前压缩区已有的优先；喂回上一版摘要前必须剥掉
            var inherited142 = new Dictionary<string, AgentService.BuildStateEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["run_build"] = new("run_build", "target=current", "构建失败（退出码 1）", ""),
            };
            var summaryWithBuild142 = "## 【用户目标】\n修 flutter 构建" + formatted142;
            AgentService.MergeBuildStatesFromSummary(summaryWithBuild142, inherited142);
            var okMerge142 = inherited142.Count == 3
                && inherited142["run_build"].Args.Contains("target=current")
                && inherited142["run_tests"].Verdict.Contains("测试通过");
            var stripped142 = AgentService.StripBuildState(summaryWithBuild142);
            var okStrip142 = !stripped142.Contains("<build-state>")
                && stripped142.Contains("修 flutter 构建")
                && AgentService.StripBuildState("## 【用户目标】\n无构建") == "## 【用户目标】\n无构建";
            Console.WriteLine($"  继承与剥离: {(okMerge142 && okStrip142 ? "OK" : "FAIL")}");

            var okBuildState142 = okCollect142 && okFormat142 && okMerge142 && okStrip142;
            Console.WriteLine($"  【测试 3.142】{(okBuildState142 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.143 Claude Code 兼容插件（PluginManifest / PluginStore / 多根技能）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.143】Claude Code 兼容插件（清单解析/钩子映射/登记/多根技能）");

            var temp143 = Path.Combine(Path.GetTempPath(), "skagent-e2e143-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp143);

            static void WriteFile143(string path, string content)
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, content, new UTF8Encoding(false));
            }

            try
            {
                // ① PluginManifest：正常清单（显式组件目录 + 内联 MCP + 默认 .mcp.json + 钩子）
                var pluginA143 = Path.Combine(temp143, "plugin-a");
                WriteFile143(Path.Combine(pluginA143, ".claude-plugin", "plugin.json"), """
                    {
                      "name": "demo-plugin",
                      "version": "1.2.3",
                      "description": "演示插件",
                      "author": { "name": "测试作者" },
                      "homepage": "https://example.com/demo",
                      "skills": "my-skills",
                      "commands": ["cmds"],
                      "agents": "my-agents",
                      "hooks": "hooks/custom.json",
                      "mcpServers": { "demo": { "type": "http", "url": "http://127.0.0.1:9999/mcp" } }
                    }
                    """);
                WriteFile143(Path.Combine(pluginA143, "my-skills", "skill-a", "SKILL.md"),
                    "---\nname: skill-a\ndescription: 插件技能 A\n---\n\n# A\n");
                WriteFile143(Path.Combine(pluginA143, "cmds", "hello.md"), "# hello\n");
                WriteFile143(Path.Combine(pluginA143, "my-agents", "reviewer.md"), "# reviewer\n");
                WriteFile143(Path.Combine(pluginA143, "hooks", "custom.json"),
                    """{ "hooks": { "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "echo hi", "timeout": 5 } ] } ] } }""");
                WriteFile143(Path.Combine(pluginA143, ".mcp.json"),
                    """{ "mcpServers": { "extra": { "type": "http", "url": "http://127.0.0.1:9998/mcp" } } }""");

                var okLoadA143 = PluginManifest.TryLoad(pluginA143, true, "持久化", out var manifestA143, out var messagesA143)
                    && manifestA143 is not null
                    && manifestA143.Name == "demo-plugin"
                    && manifestA143.Version == "1.2.3"
                    && manifestA143.Description == "演示插件"
                    && manifestA143.Author == "测试作者"
                    && manifestA143.Homepage == "https://example.com/demo"
                    && manifestA143.Enabled
                    && manifestA143.Source == "持久化"
                    && manifestA143.SkillPaths.Count == 1
                    && manifestA143.SkillPaths[0].EndsWith("my-skills", StringComparison.OrdinalIgnoreCase)
                    && manifestA143.CommandPaths.Count == 1
                    && manifestA143.AgentPaths.Count == 1
                    && manifestA143.HookFiles.Count == 1
                    && manifestA143.Hooks.Count == 1
                    && manifestA143.Hooks[0].Event == "preToolUse"
                    && manifestA143.Hooks[0].Matcher == "run_command"
                    && manifestA143.Hooks[0].Command == "echo hi"
                    && manifestA143.Hooks[0].TimeoutSeconds == 5
                    && manifestA143.McpEntries.Count == 2
                    && messagesA143.Count == 0;
                Console.WriteLine($"  正常清单解析: {(okLoadA143 ? "OK" : "FAIL")}");

                // ② 缺清单 / 名字非法 / 路径越界 / 重名批量加载
                var noManifest143 = Path.Combine(temp143, "no-manifest");
                Directory.CreateDirectory(noManifest143);
                var okMissing143 = !PluginManifest.TryLoad(noManifest143, true, "持久化", out _, out var missingMessages143)
                    && missingMessages143.Any(m => m.Contains("缺少清单文件"));

                var badName143 = Path.Combine(temp143, "bad-name");
                WriteFile143(Path.Combine(badName143, ".claude-plugin", "plugin.json"),
                    """{ "name": "Bad Name!", "version": "1.0" }""");
                var okBadName143 = !PluginManifest.TryLoad(badName143, true, "持久化", out _, out var badNameMessages143)
                    && badNameMessages143.Any(m => m.Contains("插件名不合法"));

                var escape143 = Path.Combine(temp143, "escape");
                WriteFile143(Path.Combine(escape143, ".claude-plugin", "plugin.json"),
                    """{ "name": "escape-plugin", "skills": "../../outside" }""");
                var okEscape143 = PluginManifest.TryLoad(escape143, true, "持久化", out var escapeManifest143, out var escapeMessages143)
                    && escapeManifest143 is not null
                    && escapeManifest143.SkillPaths.Count == 0
                    && escapeMessages143.Any(m => m.Contains("路径越出插件目录"));

                var pluginDup143 = Path.Combine(temp143, "plugin-dup");
                WriteFile143(Path.Combine(pluginDup143, ".claude-plugin", "plugin.json"),
                    """{ "name": "demo-plugin" }""");
                var loadedAll143 = PluginManifest.LoadAll(
                    new[]
                    {
                        new PluginStore.PluginEntry(pluginA143, true, "持久化"),
                        new PluginStore.PluginEntry(pluginDup143, true, "持久化"),
                    }, out var loadAllMessages143);
                var okLoadAll143 = loadedAll143.Count == 1
                    && loadAllMessages143.Any(m => m.Contains("插件名重复"));
                Console.WriteLine($"  异常清单与重名跳过: {((okMissing143 && okBadName143 && okEscape143 && okLoadAll143) ? "OK" : "FAIL")}");

                // ③ 钩子解析：Claude 风格事件名 + matcher 映射 + 超时夹取；扁平风格；坏 JSON
                var claudeHooks143 = new List<ToolHookConfig>();
                var claudeHookMessages143 = new List<string>();
                PluginManifest.ParseHooksJson("""
                    {
                      "hooks": {
                        "PreToolUse": [
                          { "matcher": "Bash|Write", "hooks": [
                            { "type": "command", "command": "echo pre", "timeout": 5 },
                            { "type": "prompt", "command": "ignored" }
                          ] },
                          { "matcher": "*", "hooks": [ { "type": "command", "command": "echo all" } ] }
                        ],
                        "SessionStart": [ { "matcher": "all", "hooks": [ { "type": "command", "command": "echo start", "timeout": 9999 } ] } ],
                        "NopeEvent": [ { "matcher": "*", "hooks": [ { "type": "command", "command": "echo nope" } ] } ]
                      }
                    }
                    """, "hooks.json", claudeHooks143, claudeHookMessages143);
                var okClaudeHooks143 = claudeHooks143.Count == 3
                    && claudeHooks143[0].Event == "preToolUse"
                    && claudeHooks143[0].Matcher == "run_command|write_file"
                    && claudeHooks143[0].Command == "echo pre"
                    && claudeHooks143[0].TimeoutSeconds == 5
                    && claudeHooks143[1].Matcher == ".*"
                    && claudeHooks143[1].TimeoutSeconds == 30
                    && claudeHooks143[2].Event == "sessionStart"
                    && claudeHooks143[2].Matcher == ".*"
                    && claudeHooks143[2].TimeoutSeconds == 300
                    && claudeHookMessages143.Any(m => m.Contains("不支持的钩子类型"))
                    && claudeHookMessages143.Any(m => m.Contains("未知钩子事件"));

                var flatHooks143 = new List<ToolHookConfig>();
                var flatMessages143 = new List<string>();
                PluginManifest.ParseHooksJson(
                    """{ "hooks": [ { "event": "preToolUse", "matcher": "Read|Glob", "command": "echo flat", "timeoutSeconds": 2 } ] }""",
                    "flat.json", flatHooks143, flatMessages143);
                var okFlatHooks143 = flatHooks143.Count == 1
                    && flatHooks143[0].Event == "preToolUse"
                    && flatHooks143[0].Matcher == "read_file|glob"
                    && flatHooks143[0].TimeoutSeconds == 2
                    && flatMessages143.Count == 0;

                var badHookMessages143 = new List<string>();
                PluginManifest.ParseHooksJson("not json", "bad.json", new List<ToolHookConfig>(), badHookMessages143);
                var okBadHook143 = badHookMessages143.Any(m => m.Contains("不是有效 JSON"));
                Console.WriteLine($"  钩子解析与映射: {((okClaudeHooks143 && okFlatHooks143 && okBadHook143) ? "OK" : "FAIL")}");

                // ④ PluginStore：保存/读取往返、坏文件退化、配置+持久化合并、增删启停、子命令解析
                var storePath143 = Path.Combine(temp143, "state", "plugins.json");
                var entries143 = new List<PluginStore.PluginEntry>
                {
                    new(PluginStore.NormalizePath(pluginA143), true, "持久化"),
                    new(PluginStore.NormalizePath(pluginDup143), false, "持久化"),
                };
                var okSave143 = PluginStore.Save(storePath143, entries143, out var saveError143) && saveError143 is null;
                var reloaded143 = PluginStore.Load(storePath143);
                var okRoundtrip143 = okSave143 && reloaded143.Count == 2
                    && reloaded143[0].Enabled && !reloaded143[1].Enabled
                    && reloaded143[0].Source == "持久化";

                WriteFile143(storePath143, "{ broken json");
                var okBadStore143 = PluginStore.Load(storePath143).Count == 0;

                var merged143 = PluginStore.Merge(
                    new[]
                    {
                        new PluginStore.PluginEntry(pluginA143, false, "持久化"),
                        new PluginStore.PluginEntry(pluginDup143, true, "持久化"),
                    },
                    new[] { "plugin-a", Path.Combine(temp143, "plugin-b") },
                    temp143);
                var okMerge143 = merged143.Count == 3
                    && merged143[0].Enabled && merged143[0].Source == "配置"
                    && merged143[0].Path.EndsWith("plugin-a", StringComparison.OrdinalIgnoreCase)
                    && merged143[1].Enabled && merged143[1].Source == "配置"
                    && merged143[1].Path.EndsWith("plugin-b", StringComparison.OrdinalIgnoreCase)
                    && merged143[2].Source == "持久化"
                    && merged143[2].Path.EndsWith("plugin-dup", StringComparison.OrdinalIgnoreCase);

                var addEntries143 = new List<PluginStore.PluginEntry>();
                // 终端拖拽进来的路径常带引号，应被去掉
                var okAddOk143 = PluginStore.Add(addEntries143, "\"plugin-a\"", temp143, "持久化", out _) && addEntries143.Count == 1;
                var okAddDup143 = !PluginStore.Add(addEntries143, pluginA143, temp143, "持久化", out var addDupError143)
                    && addDupError143.Contains("已登记");
                var okAddMissing143 = !PluginStore.Add(addEntries143, "no-such-dir", temp143, "持久化", out var addMissingError143)
                    && addMissingError143.Contains("不存在");
                var okDisable143 = PluginStore.SetEnabled(addEntries143, pluginA143, false) && !addEntries143[0].Enabled;
                var okEnable143 = PluginStore.SetEnabled(addEntries143, pluginA143, true) && addEntries143[0].Enabled;
                var okRemove143 = PluginStore.Remove(addEntries143, pluginA143) && addEntries143.Count == 0;
                var okRemoveMissing143 = !PluginStore.Remove(addEntries143, pluginA143);
                Console.WriteLine($"  登记清单: {((okRoundtrip143 && okBadStore143 && okMerge143 && okAddOk143 && okAddDup143 && okAddMissing143 && okDisable143 && okEnable143 && okRemove143 && okRemoveMissing143) ? "OK" : "FAIL")}");

                var pc143 = new[]
                {
                    PluginStore.ParseCommand(""),
                    PluginStore.ParseCommand("ls"),
                    PluginStore.ParseCommand("info"),
                    PluginStore.ParseCommand("info demo"),
                    PluginStore.ParseCommand("add ./x"),
                    PluginStore.ParseCommand("rm demo"),
                    PluginStore.ParseCommand("on demo"),
                    PluginStore.ParseCommand("off demo"),
                    PluginStore.ParseCommand("reload"),
                    PluginStore.ParseCommand("blah"),
                };
                var okParse143 = pc143[0].Action == "list" && pc143[1].Action == "list"
                    && pc143[2].Action == "info" && (pc143[2].Error?.Contains("用法") ?? false)
                    && pc143[3].Action == "info" && pc143[3].Argument == "demo"
                    && pc143[4].Action == "add" && pc143[4].Argument == "./x"
                    && pc143[5].Action == "remove" && pc143[5].Argument == "demo"
                    && pc143[6].Action == "enable" && pc143[7].Action == "disable"
                    && pc143[8].Action == "reload"
                    && pc143[9].Action == "unknown" && (pc143[9].Error?.Contains("未知子命令") ?? false);
                Console.WriteLine($"  子命令解析: {(okParse143 ? "OK" : "FAIL")}");

                // ⑤ 技能多根：项目优先、插件来源标注、插件技能只读
                var projectSkills143 = Path.Combine(temp143, "project-skills");
                var pluginSkills143 = Path.Combine(temp143, "plugin-skills");
                WriteFile143(Path.Combine(projectSkills143, "shared-skill", "SKILL.md"),
                    "---\nname: shared-skill\ndescription: 项目版\n---\n\n# 项目版内容\n");
                WriteFile143(Path.Combine(projectSkills143, "project-only", "SKILL.md"),
                    "---\nname: project-only\ndescription: 仅项目\n---\n\n# 项目技能\n");
                WriteFile143(Path.Combine(pluginSkills143, "shared-skill", "SKILL.md"),
                    "---\nname: shared-skill\ndescription: 插件版\n---\n\n# 插件版内容\n");
                WriteFile143(Path.Combine(pluginSkills143, "plugin-only", "SKILL.md"),
                    "---\nname: plugin-only\ndescription: 仅插件\n---\n\n# 插件技能内容\n");

                var skillPlugin143 = new SkillRegistryPlugin(projectSkills143, temp143, [pluginSkills143]);
                using var skillsDoc143 = JsonDocument.Parse(skillPlugin143.ListSkills());
                var skillItems143 = skillsDoc143.RootElement.EnumerateArray()
                    .Select(e => (
                        Name: e.GetProperty("name").GetString() ?? "",
                        Description: e.GetProperty("description").GetString() ?? "",
                        Source: e.GetProperty("source").GetString() ?? ""))
                    .ToList();
                var okList143 = skillItems143.Count == 3
                    && skillItems143.Count(x => x.Name == "shared-skill") == 1
                    && skillItems143.Single(x => x.Name == "shared-skill").Description == "项目版"
                    && skillItems143.Single(x => x.Name == "shared-skill").Source == "项目"
                    && skillItems143.Single(x => x.Name == "plugin-only").Source == "插件"
                    && skillItems143.Single(x => x.Name == "project-only").Source == "项目";
                var okRead143 = skillPlugin143.ReadSkill("plugin-only").Contains("插件技能内容");
                var okCreateDup143 = skillPlugin143.CreateSkill("plugin-only", "x", "# x").Contains("已存在同名技能");
                var okEditPlugin143 = skillPlugin143.EditSkill("plugin-only", "# changed").Contains("来自插件（只读）");
                var okDeletePlugin143 = skillPlugin143.DeleteSkill("plugin-only").Contains("来自插件（只读）");
                Console.WriteLine($"  技能多根与只读: {((okList143 && okRead143 && okCreateDup143 && okEditPlugin143 && okDeletePlugin143) ? "OK" : "FAIL")}");

                // ⑥ 项目 .claude/skills 扁平布局（<分类>/<name>.md）：来源标注「项目（.claude）」、可读、项目技能优先
                var claudeSkillsRoot143 = Path.Combine(temp143, "claude-project", ".claude", "skills");
                WriteFile143(Path.Combine(claudeSkillsRoot143, "backend", "demo-skill.md"),
                    "---\nname: demo-skill\ndescription: 扁平布局技能\n---\n\n# 扁平技能内容\n");
                WriteFile143(Path.Combine(claudeSkillsRoot143, "frontend", "flat-dup.md"),
                    "---\nname: flat-dup\ndescription: 扁平版本\n---\n\n# 扁平版本内容\n");
                WriteFile143(Path.Combine(projectSkills143, "flat-dup", "SKILL.md"),
                    "---\nname: flat-dup\ndescription: 项目版本\n---\n\n# 项目版本内容\n");

                var flatSkillPlugin143 = new SkillRegistryPlugin(projectSkills143, temp143);
                flatSkillPlugin143.SetProjectExtraRoots([claudeSkillsRoot143]);
                using var flatSkillsDoc143 = JsonDocument.Parse(flatSkillPlugin143.ListSkills());
                var flatSkillItems143 = flatSkillsDoc143.RootElement.EnumerateArray()
                    .Select(e => (
                        Name: e.GetProperty("name").GetString() ?? "",
                        Description: e.GetProperty("description").GetString() ?? "",
                        Source: e.GetProperty("source").GetString() ?? ""))
                    .ToList();
                var okFlatList143 = flatSkillItems143.Single(x => x.Name == "demo-skill").Source == "项目（.claude）"
                    && flatSkillItems143.Single(x => x.Name == "demo-skill").Description == "扁平布局技能"
                    && flatSkillItems143.Count(x => x.Name == "flat-dup") == 1
                    && flatSkillItems143.Single(x => x.Name == "flat-dup").Description == "项目版本"
                    && flatSkillItems143.Single(x => x.Name == "flat-dup").Source == "项目";
                var okFlatRead143 = flatSkillPlugin143.ReadSkill("demo-skill").Contains("扁平技能内容")
                    && flatSkillPlugin143.ReadSkill("flat-dup").Contains("项目版本内容");
                // 扁平来源只读：写入落到项目技能根，不改 .claude
                var okFlatReadonly143 = flatSkillPlugin143.EditSkill("demo-skill", "# changed").Contains("项目（.claude）（只读）")
                    && File.Exists(Path.Combine(claudeSkillsRoot143, "backend", "demo-skill.md"))
                    && !File.Exists(Path.Combine(projectSkills143, "demo-skill", "SKILL.md"));
                Console.WriteLine($"  .claude/skills 扁平布局: {((okFlatList143 && okFlatRead143 && okFlatReadonly143) ? "OK" : "FAIL")}");

                // ⑦ 项目 .claude/settings.json 里的钩子：Claude 风格 PreToolUse + Edit/Write 映射、缺失文件为空
                var claudeProject143 = Path.Combine(temp143, "claude-project");
                var claudeSettings143 = Path.Combine(claudeProject143, ".claude", "settings.json");
                WriteFile143(claudeSettings143,
                    """
                    {
                      "hooks": {
                        "PreToolUse": [
                          { "matcher": "Edit", "hooks": [ { "type": "command", "command": "powershell.exe -ExecutionPolicy Bypass -File .claude/hooks/pre-edit.ps1", "timeout": 60 } ] },
                          { "matcher": "Write", "hooks": [ { "type": "command", "command": "powershell.exe -ExecutionPolicy Bypass -File .claude/hooks/pre-write.ps1", "timeout": 60 } ] }
                        ]
                      }
                    }
                    """);
                var claudeSettingsHooks143 = new List<ToolHookConfig>();
                var claudeSettingsMessages143 = new List<string>();
                // 与 AgentService.ClaudeSettingsHooks 同一条路径：按编码读文件 → ParseHooksJson
                var claudeSettingsText143 = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(claudeSettings143)).Text;
                PluginManifest.ParseHooksJson(claudeSettingsText143, claudeSettings143, claudeSettingsHooks143, claudeSettingsMessages143);
                var okClaudeSettingsHooks143 = claudeSettingsHooks143.Count == 2
                    && claudeSettingsHooks143[0].Event == "preToolUse"
                    && claudeSettingsHooks143[0].Matcher == "edit_file"
                    && claudeSettingsHooks143[0].Command.Contains("pre-edit.ps1")
                    && claudeSettingsHooks143[0].TimeoutSeconds == 60
                    && claudeSettingsHooks143[1].Matcher == "write_file"
                    && claudeSettingsHooks143[1].Command.Contains("pre-write.ps1")
                    && claudeSettingsHooks143[1].TimeoutSeconds == 60
                    && claudeSettingsMessages143.Count == 0;
                var okMissingSettings143 = !File.Exists(Path.Combine(claudeProject143, ".claude", "no-such-settings.json"));
                Console.WriteLine($"  .claude/settings.json 钩子: {((okClaudeSettingsHooks143 && okMissingSettings143) ? "OK" : "FAIL")}");

                var okPlugin143 = okLoadA143 && okMissing143 && okBadName143 && okEscape143 && okLoadAll143
                    && okClaudeHooks143 && okFlatHooks143 && okBadHook143
                    && okRoundtrip143 && okBadStore143 && okMerge143 && okAddOk143 && okAddDup143
                    && okAddMissing143 && okDisable143 && okEnable143 && okRemove143 && okRemoveMissing143
                    && okParse143 && okList143 && okRead143 && okCreateDup143 && okEditPlugin143 && okDeletePlugin143
                    && okFlatList143 && okFlatRead143 && okFlatReadonly143
                    && okClaudeSettingsHooks143 && okMissingSettings143;
                Console.WriteLine($"  【测试 3.143】{(okPlugin143 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(temp143, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.144 会话格式版本头与事件脊柱（header / turn / step / request / attempt）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.144】会话事件脊柱（版本头/turn/step/request/attempt/回退与旧格式兼容）");

            var temp144 = Path.Combine(Path.GetTempPath(), "skagent-e2e144-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp144);

            static string Role144(string line)
            {
                using var doc = JsonDocument.Parse(line);
                return doc.RootElement.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
                    ? r.GetString() ?? ""
                    : "";
            }

            static int IntOf144(JsonElement e, string name) =>
                e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : int.MinValue;

            static long LongOf144(JsonElement e, string name) =>
                e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : long.MinValue;

            static string StrOf144(JsonElement e, string name) =>
                e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

            try
            {
                // ① 新会话：第一次写入前补 header（首行、版本号、时间戳），且不进入 LoadRawLines
                var newRoot144 = Path.Combine(temp144, "new");
                Directory.CreateDirectory(newRoot144);
                var store144 = new SessionStore(newRoot144);
                store144.AppendUser("第一句");
                var file144 = Path.Combine(newRoot144, store144.SessionId + ".jsonl");
                var raw144 = File.ReadAllLines(file144, Encoding.UTF8)
                    .Where(l => !string.IsNullOrWhiteSpace(l)).ToList();

                var headerVersion144 = 0;
                var headerHasTs144 = false;
                using (var headerDoc144 = JsonDocument.Parse(raw144[0]))
                {
                    var headerRoot144 = headerDoc144.RootElement;
                    if (headerRoot144.TryGetProperty("version", out var hv144) && hv144.TryGetInt32(out var hvv144))
                        headerVersion144 = hvv144;
                    headerHasTs144 = headerRoot144.TryGetProperty("ts", out var hts144)
                        && hts144.ValueKind == JsonValueKind.String;
                }
                var okHeader144 = raw144.Count == 3   // header + user + session/title
                    && Role144(raw144[0]) == "header"
                    && Role144(raw144[1]) == "user"
                    && Role144(raw144[2]) == "session/title"
                    && headerVersion144 == SessionStore.CurrentVersion
                    && headerHasTs144
                    && store144.LoadRawLines().Count == 2
                    && store144.LoadRawLines().All(l => Role144(l) != "header");
                Console.WriteLine($"  版本头（首行/版本/读取侧不可见）: {(okHeader144 ? "OK" : "FAIL")}");

                // ② 事件 API：只增记录、字段齐全、顺序可还原「一轮两步」的执行轨迹
                store144.AppendTurnStart(1, "demo-model");
                store144.AppendUser("第一条任务");
                store144.AppendStepStart(1, 1);
                store144.AppendRequestHeader(1, 1, 1, "demo-model", 3, 1234, 4096, true);
                store144.AppendAttempt(1, 1, 1, "ok", 250, 12, 1);
                store144.AppendStepEnd(1, 1, 2);
                store144.AppendAssistant("完成");
                store144.AppendTurnEnd(1, "ok", 2, 1);

                var rawAll144 = File.ReadAllLines(file144, Encoding.UTF8)
                    .Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
                var roles144 = rawAll144.Select(Role144).ToList();
                var expectedRoles144 = new[]
                {
                    "header", "user", "session/title", "turn/start", "user", "step/start", "request/header",
                    "assistant/attempt", "step/end", "assistant", "turn/end",
                };

                JsonElement Find144(string role)
                {
                    foreach (var line in rawAll144)
                    {
                        using var lineDoc144 = JsonDocument.Parse(line);
                        if (lineDoc144.RootElement.TryGetProperty("role", out var roleEl144)
                            && roleEl144.GetString() == role)
                            return lineDoc144.RootElement.Clone();
                    }
                    throw new InvalidOperationException("缺少事件行: " + role);
                }

                var turnStart144 = Find144("turn/start");
                var req144 = Find144("request/header");
                var attempt144 = Find144("assistant/attempt");
                var stepEnd144 = Find144("step/end");
                var turnEnd144 = Find144("turn/end");
                var okEvents144 = roles144.SequenceEqual(expectedRoles144)
                    && IntOf144(turnStart144, "turn") == 1
                    && StrOf144(turnStart144, "model") == "demo-model"
                    && IntOf144(req144, "turn") == 1 && IntOf144(req144, "step") == 1
                    && IntOf144(req144, "attempt") == 1
                    && StrOf144(req144, "model") == "demo-model"
                    && IntOf144(req144, "messages") == 3
                    && LongOf144(req144, "estimatedTokens") == 1234
                    && IntOf144(req144, "maxTokens") == 4096
                    && req144.TryGetProperty("streaming", out var streaming144)
                    && streaming144.ValueKind == JsonValueKind.True
                    && StrOf144(attempt144, "outcome") == "ok"
                    && LongOf144(attempt144, "latencyMs") == 250
                    && IntOf144(attempt144, "contentChars") == 12
                    && IntOf144(attempt144, "toolCalls") == 1
                    && IntOf144(stepEnd144, "toolCalls") == 2
                    && StrOf144(turnEnd144, "outcome") == "ok"
                    && IntOf144(turnEnd144, "replyChars") == 2
                    && IntOf144(turnEnd144, "steps") == 1;
                Console.WriteLine($"  事件序列与字段: {(okEvents144 ? "OK" : "FAIL")}");

                // ③ 续聊：MaxTurnNumber 恢复编号；事件行不参与历史重建
                var maxTurn144 = SessionStore.MaxTurnNumber(store144.LoadRawLines());
                var rebuilt144 = AgentService.BuildResumedHistory(
                    store144.LoadRawLines(), new ChatMessageContent(AuthorRole.System, "系统提示"));
                var okResume144 = maxTurn144 == 1
                    && rebuilt144.Count == 4
                    && rebuilt144[0].Role == AuthorRole.System
                    && rebuilt144[1].Role == AuthorRole.User && (rebuilt144[1].Content ?? "") == "第一句"
                    && rebuilt144[2].Role == AuthorRole.User && (rebuilt144[2].Content ?? "") == "第一条任务"
                    && rebuilt144[3].Role == AuthorRole.Assistant && (rebuilt144[3].Content ?? "") == "完成";
                Console.WriteLine($"  续聊编号与历史重建: {(okResume144 ? "OK" : "FAIL")}");

                // ④ /rewind：按内容记录计数、保护 header、连带清理切点之后的事件行
                // 注意 LoadRawLines 只过滤 header（事件行保留给事件读取者），所以这里按 role 核对。
                var trim1Ok144 = store144.TrimTrailing(1) == 1
                    && store144.LoadRawLines().Select(Role144).SequenceEqual(new[] { "user", "session/title", "turn/start", "user" });
                var trim2Ok144 = store144.TrimTrailing(1) == 1
                    && store144.LoadRawLines().Select(Role144).SequenceEqual(new[] { "user" });
                var trim3Ok144 = store144.TrimTrailing(1) == 1 && store144.LoadRawLines().Count == 0;
                var rawEnd144 = File.ReadAllLines(file144, Encoding.UTF8)
                    .Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
                var trim4Ok144 = store144.TrimTrailing(5) == 0
                    && rawEnd144.Count == 1 && Role144(rawEnd144[0]) == "header";
                var okTrim144 = trim1Ok144 && trim2Ok144 && trim3Ok144 && trim4Ok144;
                Console.WriteLine($"  回退按内容记录（header 保留）: {(okTrim144 ? "OK" : "FAIL")}");

                // ⑤ 旧 v0 文件（无 header）：追加事件不补写文件头，读取/重建/回退照常
                var oldRoot144 = Path.Combine(temp144, "old");
                Directory.CreateDirectory(oldRoot144);
                var oldFile144 = Path.Combine(oldRoot144, "old-session.jsonl");
                File.WriteAllLines(oldFile144, new[]
                {
                    """{"role":"user","ts":"2026-01-01T00:00:00","content":"旧的第一句"}""",
                    """{"role":"assistant","ts":"2026-01-01T00:00:01","content":"旧回复"}""",
                }, new UTF8Encoding(false));

                var oldStore144 = new SessionStore(oldRoot144, "old-session");
                oldStore144.AppendTurnStart(1, "old-model");
                oldStore144.AppendStepStart(1, 1);
                oldStore144.AppendRequestHeader(1, 1, 1, "old-model", 2, 100, 2048, false);
                oldStore144.AppendAttempt(1, 1, 1, "error", 5, 0, 0, "boom");
                oldStore144.AppendStepEnd(1, 1, 0);
                oldStore144.AppendUser("新的一句");
                oldStore144.AppendTurnEnd(1, "error", 0, 1);

                var oldRaw144 = File.ReadAllLines(oldFile144, Encoding.UTF8)
                    .Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
                var oldLines144 = oldStore144.LoadRawLines();
                var oldRebuilt144 = AgentService.BuildResumedHistory(
                    oldLines144, new ChatMessageContent(AuthorRole.System, "系统提示"));
                JsonElement oldAttempt144;
                using (var oldAttemptDoc144 = JsonDocument.Parse(
                    oldRaw144[oldRaw144.FindIndex(l => Role144(l) == "assistant/attempt")]))
                    oldAttempt144 = oldAttemptDoc144.RootElement.Clone();
                var okOld144 = oldRaw144.Count == 9
                    && Role144(oldRaw144[0]) == "user"
                    && oldRaw144.All(l => Role144(l) != "header")
                    && oldLines144.Count == 9
                    && SessionStore.MaxTurnNumber(oldLines144) == 1
                    && oldRebuilt144.Count == 4
                    && oldRebuilt144[0].Role == AuthorRole.System
                    && oldRebuilt144[1].Role == AuthorRole.User && (oldRebuilt144[1].Content ?? "") == "旧的第一句"
                    && oldRebuilt144[2].Role == AuthorRole.Assistant && (oldRebuilt144[2].Content ?? "") == "旧回复"
                    && oldRebuilt144[3].Role == AuthorRole.User && (oldRebuilt144[3].Content ?? "") == "新的一句"
                    && StrOf144(oldAttempt144, "outcome") == "error"
                    && StrOf144(oldAttempt144, "error") == "boom"
                    && oldStore144.TrimTrailing(1) == 1
                    && oldStore144.LoadRawLines().Count == 2;
                Console.WriteLine($"  旧格式（无 header 不补写/事件可忽略）: {(okOld144 ? "OK" : "FAIL")}");

                var ok144 = okHeader144 && okEvents144 && okResume144 && okTrim144 && okOld144;
                Console.WriteLine($"  【测试 3.144】{(ok144 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(temp144, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.145 present 交付声明与轮末改动摘要（present / BuildSince / workspace 事件）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.145】present 交付声明与轮末改动摘要（解析/校验/按轮过滤/事件落盘）");

            var temp145 = Path.Combine(Path.GetTempPath(), "skagent-e2e145-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp145);

            static string Role145(string line)
            {
                using var doc = JsonDocument.Parse(line);
                return doc.RootElement.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
                    ? r.GetString() ?? ""
                    : "";
            }

            static int IntOf145(JsonElement e, string name) =>
                e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : int.MinValue;

            static string StrOf145(JsonElement e, string name) =>
                e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

            try
            {
                // ① Parse / Format 纯函数：对象与字符串混排、相对路径、描述截断、非法输入
                var fileA145 = Path.Combine(temp145, "a.html");
                var fileB145 = Path.Combine(temp145, "sub", "b.css");
                Directory.CreateDirectory(Path.GetDirectoryName(fileB145)!);
                File.WriteAllText(fileA145, "<html></html>", new UTF8Encoding(false));
                File.WriteAllText(fileB145, "body{}", new UTF8Encoding(false));

                var parsed145 = PresentPlugin.Parse(
                    """[{"path":"a.html","description":"主页面"},{"file":"sub/b.css"}]""", temp145);
                var longDesc145 = new string('描', PresentPlugin.MaxDescriptionLength + 20);
                var parsedLong145 = PresentPlugin.Parse(
                    JsonSerializer.Serialize(new[] { new { path = "a.html", description = longDesc145 } }), temp145);
                var parseBadObject145 = false;
                try { PresentPlugin.Parse("""[{"description":"没有路径"}]""", temp145); }
                catch (FormatException) { parseBadObject145 = true; }
                var parseBadJson145 = false;
                try { PresentPlugin.Parse("{not json", temp145); }
                catch (FormatException) { parseBadJson145 = true; }
                var parseBadTop145 = false;
                try { PresentPlugin.Parse("""{"path":"a.html"}""", temp145); }
                catch (FormatException) { parseBadTop145 = true; }

                var format145 = PresentPlugin.Format(parsed145, temp145);
                var okParse145 = parsed145.Count == 2
                    && parsed145[0].Path == Path.GetFullPath(fileA145)
                    && parsed145[0].Description == "主页面"
                    && parsed145[1].Path == Path.GetFullPath(fileB145)
                    && parsed145[1].Description == ""
                    && parsedLong145.Count == 1
                    && parsedLong145[0].Description.Length == PresentPlugin.MaxDescriptionLength + 1
                    && parsedLong145[0].Description.EndsWith('…')
                    && parseBadObject145 && parseBadJson145 && parseBadTop145
                    && format145.StartsWith("* 交付物 2 个", StringComparison.Ordinal)
                    && format145.Contains("\n  - a.html — 主页面", StringComparison.Ordinal)
                    && format145.Contains("\n  - sub/b.css", StringComparison.Ordinal)
                    && !format145.Contains('│') && !format145.Contains('┌') && !format145.Contains('└')
                    // 长描述按显示宽度折行，续行缩进到正文列
                    && PresentPlugin.Format(parsedLong145, temp145, 20).Split('\n').Skip(1)
                        .All(l => l.StartsWith("  - ", StringComparison.Ordinal)
                            || l.StartsWith("    ", StringComparison.Ordinal));
                Console.WriteLine($"  解析与渲染: {(okParse145 ? "OK" : "FAIL")}");

                // ② Present：真实存在校验、目录不算交付物、空清单、超过 8 个截断、回调
                var presented145 = new List<PresentPlugin.Deliverable>();
                var present145 = new PresentPlugin(temp145) { OnPresented = files => presented145.AddRange(files) };

                var presentOk145 = present145.Present(
                    """[{"path":"a.html","description":"主页面"},{"path":"sub/b.css"}]""");
                var presentMissing145 = present145.Present("""[{"path":"nope.html"}]""");
                var presentDir145 = present145.Present("""["."]""");
                var presentEmpty145 = present145.Present("[]");

                for (var i = 1; i <= 9; i++)
                    File.WriteAllText(Path.Combine(temp145, $"f{i}.html"), "<html></html>", new UTF8Encoding(false));
                var nineJson145 = JsonSerializer.Serialize(
                    Enumerable.Range(1, 9).Select(i => new { path = $"f{i}.html" }).ToArray());
                var presentNine145 = present145.Present(nineJson145);

                var okPresent145 = presentOk145 == "已声明 2 个交付物。"
                    && presented145.Count == 10   // 前两次 2 个 + 截断后 8 个
                    && presented145[0].Description == "主页面"
                    && presentMissing145.StartsWith("交付声明失败：", StringComparison.Ordinal)
                    && presentMissing145.Contains("nope.html", StringComparison.Ordinal)
                    && presentMissing145.Contains("**不存在**", StringComparison.Ordinal)
                    && !presentMissing145.Contains("**目录**", StringComparison.Ordinal)
                    // 目录单独说清楚（旧文案把「目录」和「不存在」混成一句，模型据此去确认路径）
                    && presentDir145.StartsWith("交付声明失败：", StringComparison.Ordinal)
                    && presentDir145.Contains("**目录**", StringComparison.Ordinal)
                    && presentDir145.Contains("逐个声明", StringComparison.Ordinal)
                    && !presentDir145.Contains("**不存在**", StringComparison.Ordinal)
                    && presentEmpty145.StartsWith("交付声明失败：", StringComparison.Ordinal)
                    && presentNine145.Contains("已声明 8 个交付物", StringComparison.Ordinal)
                    && presentNine145.Contains("超过上限 8", StringComparison.Ordinal)
                    && !ToolFailure.IsFailure("present", presentOk145)
                    && ToolFailure.IsFailure("present", presentMissing145);
                Console.WriteLine($"  Present 校验与截断: {(okPresent145 ? "OK" : "FAIL")}");

                // ②b 省略 files：按宿主给的本轮改动自动生成清单（不需要模型把路径抄一遍）
                var autoPresented145 = new List<PresentPlugin.Deliverable>();
                var presentAuto145 = new PresentPlugin(temp145)
                {
                    OnPresented = files => autoPresented145.AddRange(files),
                    AutoFiles = () => [new PresentPlugin.Deliverable(fileA145, "写入文件"),
                                       new PresentPlugin.Deliverable(fileB145, "")],
                };
                var presentAutoOk145 = presentAuto145.Present();
                var presentAutoNone145 = new PresentPlugin(temp145) { AutoFiles = () => [] };
                var presentAutoEmpty145 = presentAutoNone145.Present();

                var okPresentAuto145 = presentAutoOk145 == "已声明 2 个交付物（按本轮改动自动生成）。"
                    && autoPresented145.Count == 2
                    && autoPresented145[0].Path == fileA145
                    && presentAutoEmpty145.StartsWith("交付声明失败：", StringComparison.Ordinal)
                    && presentAutoEmpty145.Contains("本轮没有可交付的改动", StringComparison.Ordinal)
                    && ToolFailure.IsFailure("present", presentAutoEmpty145);
                Console.WriteLine($"  Present 省略 files 自动取本轮改动: {(okPresentAuto145 ? "OK" : "FAIL")}");

                // ③ BuildSince：只归并本轮新增的改动（上一轮的改动不混进来）
                var changeDir145 = Path.Combine(temp145, "changes");
                Directory.CreateDirectory(changeDir145);
                var journal145 = new FileChangeJournal();

                var old145 = Path.Combine(changeDir145, "old.txt");
                File.WriteAllText(old145, "旧内容", new UTF8Encoding(false));
                journal145.Record("写入文件", old145, "old.txt", false, null);
                var mark145 = journal145.LastId;   // 上一轮结束时的编号

                // 本轮：编辑上一轮的文件（净变化只应算本轮新增的那一行）
                var beforeOld145 = File.ReadAllBytes(old145);
                File.WriteAllText(old145, "旧内容\n新增一行", new UTF8Encoding(false));
                journal145.Record("编辑文件", old145, "old.txt", true, beforeOld145);

                // 本轮：新建 + 追加（同一文件只算一次净变化）
                var new145 = Path.Combine(changeDir145, "new1.txt");
                File.WriteAllText(new145, "第一行", new UTF8Encoding(false));
                journal145.Record("写入文件", new145, "new1.txt", false, null);
                var beforeNew145 = File.ReadAllBytes(new145);
                File.AppendAllText(new145, "\n第二行", new UTF8Encoding(false));
                journal145.Record("追加内容", new145, "new1.txt", true, beforeNew145);

                // 本轮：新建后删除
                var gone145 = Path.Combine(changeDir145, "gone.txt");
                File.WriteAllText(gone145, "临时", new UTF8Encoding(false));
                journal145.Record("写入文件", gone145, "gone.txt", false, null);
                var beforeGone145 = File.ReadAllBytes(gone145);
                File.Delete(gone145);
                journal145.Record("删除文件", gone145, "gone.txt", true, beforeGone145);

                // 本轮：构建目录里的改动（汇总里应单独计数、不进清单）
                var skip145 = Path.Combine(changeDir145, "bin", "skip.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(skip145)!);
                File.WriteAllText(skip145, "跳过\n", new UTF8Encoding(false));
                journal145.Record("写入文件", skip145, "bin/skip.txt", false, null);

                var since145 = ChangeSet.BuildSince(journal145, mark145);
                var sincePaths145 = since145.Select(c => c.RelPath.Replace('\\', '/')).ToList();
                var summary145 = ChangeSet.Summarize(since145);
                var itemOld145 = summary145.Items.FirstOrDefault(i => i.RelPath == "old.txt");
                var itemNew145 = summary145.Items.FirstOrDefault(i => i.RelPath == "new1.txt");
                var itemGone145 = summary145.Items.FirstOrDefault(i => i.RelPath == "gone.txt");
                var okSince145 = since145.Count == 4
                    && sincePaths145.Contains("old.txt") && sincePaths145.Contains("new1.txt")
                    && sincePaths145.Contains("gone.txt") && sincePaths145.Contains("bin/skip.txt")
                    && summary145.Files == 3
                    && summary145.Ignored == 1
                    && itemOld145 is { Action: "编辑文件", Added: 1, Removed: 0, Deleted: false }
                    && itemNew145 is { Action: "写入文件", Added: 2, Removed: 0, Deleted: false }
                    && itemGone145 is { Action: "删除文件", Deleted: true }
                    && !summary145.Items.Any(i => i.RelPath.Contains("bin", StringComparison.Ordinal))
                    && summary145.Added == summary145.Items.Sum(i => i.Added)
                    && summary145.Removed == summary145.Items.Sum(i => i.Removed);
                Console.WriteLine($"  按轮过滤与汇总统计: {(okSince145 ? "OK" : "FAIL")}");

                // 轮首编号：StartTurn 记下当时的最大改动编号，present 省略 files 时用它取「本轮改动」
                // （未接检查点时也要生效——这正是没有代码检查点时的唯一轮次口径）。
                var turnJournal145 = new FileChangeJournal();
                var beforeTurn145 = Path.Combine(changeDir145, "before-turn.txt");
                File.WriteAllText(beforeTurn145, "轮到之前", new UTF8Encoding(false));
                turnJournal145.Record("写入文件", beforeTurn145, "before-turn.txt", false, null);
                var turnMark145 = turnJournal145.LastId;
                turnJournal145.StartTurn();
                var inTurn145 = Path.Combine(changeDir145, "in-turn.txt");
                File.WriteAllText(inTurn145, "本轮", new UTF8Encoding(false));
                turnJournal145.Record("写入文件", inTurn145, "in-turn.txt", false, null);
                var turnChanges145 = ChangeSet.BuildSince(turnJournal145, turnJournal145.TurnStartId);
                var okTurnStart145 = turnMark145 == 1
                    && turnJournal145.TurnStartId == turnMark145
                    && turnChanges145.Count == 1 && turnChanges145[0].RelPath == "in-turn.txt";
                Console.WriteLine($"  轮首编号（present 自动清单口径）: {(okTurnStart145 ? "OK" : "FAIL")}");

                var summaryText145 = ChangeSet.FormatWorkspaceSummary(summary145);
                var okSummaryText145 = summaryText145.Contains("本轮改动（3 个文件", StringComparison.Ordinal)
                    && summaryText145.Contains("已忽略 1 个构建/临时目录文件", StringComparison.Ordinal)
                    && summaryText145.Contains("编辑文件 old.txt", StringComparison.Ordinal)
                    && summaryText145.Contains("删除文件 gone.txt", StringComparison.Ordinal)
                    && summaryText145.StartsWith("* 本轮改动（", StringComparison.Ordinal)
                    && summaryText145.Contains("\n  - 编辑文件 old.txt", StringComparison.Ordinal)
                    && !summaryText145.Contains('│') && !summaryText145.Contains('┌')
                    && ChangeSet.FormatWorkspaceSummary(summary145, maxFiles: 2).Contains("另有 1 个文件", StringComparison.Ordinal)
                    && ChangeSet.FormatWorkspaceSummary(ChangeSet.Summarize(Array.Empty<FileChangeSnapshot>()))
                        == "（本轮无文件改动）";
                Console.WriteLine($"  汇总渲染: {(okSummaryText145 ? "OK" : "FAIL")}");

                // ④ 会话事件：deliverables/presented 与 workspace/changes 落盘、读取、回退语义
                var state145 = Path.Combine(temp145, "state");
                var store145 = new SessionStore(state145);
                store145.AppendTurnStart(1, "demo-model");
                store145.AppendUser("这是任务");
                store145.AppendPresented(1, new[] { (fileA145, "主页面") });
                store145.AppendAssistant("完成了");
                store145.AppendWorkspaceChanges(1, summary145.Items, summary145.Added, summary145.Removed);

                var lines145 = store145.LoadRawLines();
                var roles145 = lines145.Select(Role145).ToList();
                JsonElement Find145(string role)
                {
                    foreach (var line in lines145)
                    {
                        using var d = JsonDocument.Parse(line);
                        if (d.RootElement.TryGetProperty("role", out var r) && r.GetString() == role)
                            return d.RootElement.Clone();
                    }
                    throw new InvalidOperationException("缺少事件行: " + role);
                }

                var presentedLine145 = Find145("deliverables/presented");
                var changesLine145 = Find145("workspace/changes");
                var presentedFiles145 = presentedLine145.GetProperty("files");
                var changesFiles145 = changesLine145.GetProperty("files");
                var rebuilt145 = AgentService.BuildResumedHistory(
                    lines145, new ChatMessageContent(AuthorRole.System, "系统提示"));
                var okEvents145 = roles145.SequenceEqual(new[]
                    {
                        "turn/start", "user", "session/title", "deliverables/presented", "assistant", "workspace/changes",
                    })
                    && IntOf145(presentedLine145, "turn") == 1
                    && presentedFiles145.GetArrayLength() == 1
                    && StrOf145(presentedFiles145[0], "path") == fileA145
                    && StrOf145(presentedFiles145[0], "description") == "主页面"
                    && IntOf145(changesLine145, "turn") == 1
                    && IntOf145(changesLine145, "added") == summary145.Added
                    && IntOf145(changesLine145, "removed") == summary145.Removed
                    && changesFiles145.GetArrayLength() == 3
                    && changesFiles145.EnumerateArray().Any(e =>
                        StrOf145(e, "path") == "gone.txt"
                        && e.GetProperty("deleted").ValueKind == JsonValueKind.True)
                    && SessionStore.MaxTurnNumber(lines145) == 1
                    && rebuilt145.Count == 3
                    && rebuilt145[0].Role == AuthorRole.System
                    && rebuilt145[1].Role == AuthorRole.User && (rebuilt145[1].Content ?? "") == "这是任务"
                    && rebuilt145[2].Role == AuthorRole.Assistant && (rebuilt145[2].Content ?? "") == "完成了";
                Console.WriteLine($"  事件落盘与历史重建: {(okEvents145 ? "OK" : "FAIL")}");

                // 事件 role 不计入回退条数：删 1 条内容记录应删掉 assistant（跳过其后的 workspace/changes），
                // 悬在切点末尾的 presented 事件一并清理，user 保留。
                var trim145 = store145.TrimTrailing(1);
                var afterTrim145 = store145.LoadRawLines().Select(Role145).ToList();
                var okTrim145 = trim145 == 1 && afterTrim145.SequenceEqual(new[] { "turn/start", "user" });
                Console.WriteLine($"  回退只数内容记录: {(okTrim145 ? "OK" : "FAIL")}");

                // ⑤ 调用行展示：present 不把整串 JSON 当目标显示
                var tgtPresent145 = AgentService.FormatCallTarget(new FunctionCallContent(
                    "present", "PresentPlugin", null,
                    new ToolArguments { ["files"] = """[{"path":"a.html"}]""" }));
                var okTarget145 = tgtPresent145 == "声明交付物";
                Console.WriteLine($"  调用行显示: {(okTarget145 ? "OK" : "FAIL")}");

                var ok145 = okParse145 && okPresent145 && okPresentAuto145 && okSince145 && okTurnStart145
                    && okSummaryText145 && okEvents145 && okTrim145 && okTarget145;
                Console.WriteLine($"  【测试 3.145】{(ok145 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(temp145, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.146 会话标题（session/title 事件：首条消息压成 ≤30 字，列表/续聊/旧会话统一读它）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.146】会话标题：首条消息压缩/只写一次/列表与续聊可读/旧会话推导");
            var temp146 = Path.Combine(Path.GetTempPath(), "skagent-e2e146-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp146);
            try
            {
                // ① MakeTitle 纯函数：空白折叠、首尾去除、30 字截断、空输入
                var titleBasic146 = SessionStore.MakeTitle("  你好   世界\n换行\t制表  ");
                var longSource146 = new string('描', 40);
                var titleLong146 = SessionStore.MakeTitle(longSource146);
                var okMakeTitle146 = titleBasic146 == "你好 世界 换行 制表"
                    && titleLong146.Length == SessionStore.TitleMaxChars
                    && titleLong146.EndsWith("…", StringComparison.Ordinal)
                    && titleLong146[..^1] == longSource146[..(SessionStore.TitleMaxChars - 1)]
                    && SessionStore.MakeTitle("") == ""
                    && SessionStore.MakeTitle(null) == ""
                    && SessionStore.MakeTitle("   \r\n\t ") == "";
                Console.WriteLine($"  首条消息压缩为标题: {(okMakeTitle146 ? "OK" : "FAIL")}");

                // ② 首条用户消息后写一条 session/title；第二条不再写；标题与事件一致
                var store146 = new SessionStore(temp146);
                var noTitleBefore146 = store146.Title is null;
                store146.AppendTurnStart(1, "demo");
                store146.AppendUser("  生成   订单页面模板  ");
                var firstTitle146 = store146.Title;
                store146.AppendUser("第二条消息不改标题");
                var raw146 = File.ReadAllLines(Path.Combine(temp146, store146.SessionId + ".jsonl"), Encoding.UTF8);
                var titleLines146 = raw146.Where(l => l.Contains("\"session/title\"", StringComparison.Ordinal)).ToList();
                var firstUserIndex146 = Array.FindIndex(raw146, l => l.Contains("\"role\":\"user\"", StringComparison.Ordinal));
                var titleIndex146 = Array.FindIndex(raw146, l => l.Contains("\"session/title\"", StringComparison.Ordinal));
                // 序列化会把中文转成 \uXXXX，必须按 JSON 属性读回而不是字符串包含
                var parsedTitle146 = "";
                if (titleLines146.Count > 0)
                {
                    using var titleDoc146 = System.Text.Json.JsonDocument.Parse(titleLines146[0]);
                    if (titleDoc146.RootElement.TryGetProperty("title", out var titleProp146))
                        parsedTitle146 = titleProp146.GetString() ?? "";
                }
                var okTitleEvent146 = noTitleBefore146
                    && firstTitle146 == "生成 订单页面模板"
                    && store146.Title == firstTitle146
                    && titleLines146.Count == 1
                    && parsedTitle146 == firstTitle146
                    && firstUserIndex146 >= 0 && titleIndex146 == firstUserIndex146 + 1;
                Console.WriteLine($"  标题事件只写一次且紧随首条消息: {(okTitleEvent146 ? "OK" : "FAIL")}");

                // ③ /sessions 列表摘要优先读标题
                var list146 = new SessionStore(temp146).ListSessions(includeCrossBuild: false);
                var okList146 = list146.Count == 1 && list146[0].Summary == firstTitle146;
                Console.WriteLine($"/sessions 摘要使用标题: {(okList146 ? "OK" : "FAIL")}");

                // ④ 续聊载入时恢复标题（不重复写事件）
                var resumed146 = new SessionStore(temp146, store146.SessionId);
                var resumedLines146 = resumed146.LoadRawLines();
                var okResume146 = resumed146.Title == firstTitle146
                    && resumedLines146.Count(l => l.Contains("\"session/title\"", StringComparison.Ordinal)) == 1;
                Console.WriteLine($"  续聊恢复标题: {(okResume146 ? "OK" : "FAIL")}");

                // ⑤ 旧会话（无 session/title 事件）从首条用户消息推导；读取不补写
                var legacy146 = Path.Combine(temp146, "legacy146.jsonl");
                File.WriteAllText(legacy146,
                    "{\"role\":\"user\",\"ts\":\"2026-01-01T08:00:00\",\"content\":\"旧会话的第一句话\"}\n"
                    + "{\"role\":\"assistant\",\"ts\":\"2026-01-01T08:00:01\",\"content\":\"好\"}\n",
                    new UTF8Encoding(false));
                var legacyStore146 = new SessionStore(temp146, "legacy146");
                var legacyLines146 = legacyStore146.LoadRawLines();
                var legacyInfo146 = new SessionStore(temp146).ListSessions(includeCrossBuild: false)
                    .First(s => s.Id == "legacy146");
                var legacyBytes146 = File.ReadAllText(legacy146, Encoding.UTF8);
                var okLegacy146 = legacyStore146.Title == "旧会话的第一句话"
                    && legacyInfo146.Summary == "旧会话的第一句话"
                    && !legacyBytes146.Contains("session/title", StringComparison.Ordinal)
                    && legacyLines146.Count == 2;
                Console.WriteLine($"  旧会话从首条消息推导: {(okLegacy146 ? "OK" : "FAIL")}");

                var ok146 = okMakeTitle146 && okTitleEvent146 && okList146 && okResume146 && okLegacy146;
                Console.WriteLine($"  【测试 3.146】{(ok146 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(temp146, recursive: true); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // 3.147 后台任务生命周期与完成通知（job/registered·job/settled / 首次结算 / 通知注入与渲染）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.147】后台任务生命周期与完成通知（job 事件/首次结算/通知注入与渲染）");

            var temp147 = Path.Combine(Path.GetTempPath(), "skagent-e2e147-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp147);
            var registries147 = new List<BackgroundCommandRegistry>();
            try
            {
                // ① 通知格式化纯函数：前缀/PID/结果/耗时/日志尾部/截断与识别
                var started147 = new DateTime(2026, 1, 1, 10, 0, 0);
                var job147 = new BackgroundCommandRegistry.JobEvent(
                    "job-abc", 4321, "settled", "dotnet build", @"C:\logs\build.log",
                    started147, started147.AddSeconds(75), "exited", 0, "第一行\n最后一行");
                var notice147 = JobNotifications.Format(job147);
                var truncated147 = JobNotifications.Format(job147 with { Tail = new string('尾', 2000) }, 100);
                var okFormat147 = notice147.StartsWith(JobNotifications.Prefix, StringComparison.Ordinal)
                    && notice147.Contains("PID 4321", StringComparison.Ordinal)
                    && notice147.Contains("退出码 0", StringComparison.Ordinal)
                    && notice147.Contains("耗时 1m15s", StringComparison.Ordinal)
                    && notice147.Contains("dotnet build", StringComparison.Ordinal)
                    && notice147.Contains(@"C:\logs\build.log", StringComparison.Ordinal)
                    && notice147.Contains("最后一行", StringComparison.Ordinal)
                    && notice147.Contains("不是用户的新指令", StringComparison.Ordinal)
                    && truncated147.Contains(new string('尾', 100), StringComparison.Ordinal)
                    && !truncated147.Contains(new string('尾', 101), StringComparison.Ordinal)
                    && JobNotifications.IsNotification(notice147)
                    && JobNotifications.IsNotification("  " + notice147)
                    && !JobNotifications.IsNotification("你好")
                    && !JobNotifications.IsNotification(null)
                    && JobNotifications.FormatDuration(TimeSpan.FromSeconds(12)) == "12.0s"
                    && JobNotifications.FormatDuration(TimeSpan.FromSeconds(65)) == "1m05s"
                    && JobNotifications.FormatDuration(TimeSpan.FromSeconds(3725)) == "1h02m"
                    && JobNotifications.FormatDuration(TimeSpan.FromSeconds(-1)) == "0.0s";
                Console.WriteLine($"  通知格式化与识别: {(okFormat147 ? "OK" : "FAIL")}");

                // ② 真实后台命令：registered 先于 settled、字段齐全、首次结算只写一次
                var registry147 = new BackgroundCommandRegistry();
                registries147.Add(registry147);
                var events147 = new List<BackgroundCommandRegistry.JobEvent>();
                var gate147 = new object();
                registry147.Lifecycle += e => { lock (gate147) events147.Add(e); };
                BackgroundCommandRegistry.JobEvent[] Events147()
                {
                    lock (gate147) return events147.ToArray();
                }

                var start147 = registry147.Start("echo skagent-e2e-147", temp147, temp147);
                var pid147 = ParsePid(start147.Message);
                for (var i = 0; i < 100; i++)
                {
                    Thread.Sleep(50);
                    if (Events147().Any(e => e.Kind == "settled")) break;
                }
                var evs147 = Events147();
                var reg147 = evs147.FirstOrDefault(e => e.Kind == "registered");
                var set147 = evs147.FirstOrDefault(e => e.Kind == "settled");
                var okLifecycle147 = start147.Ok
                    && pid147 > 0
                    && evs147.Length == 2
                    && evs147[0].Kind == "registered"
                    && reg147 is not null && reg147.JobId.Length == 32 && reg147.Pid == pid147
                    && reg147.SettledAt is null && reg147.Command.Contains("echo skagent-e2e-147")
                    && reg147.LogPath.Length > 0
                    && set147 is not null && set147.JobId == reg147.JobId && set147.Outcome == "exited"
                    && set147.ExitCode == 0 && set147.Tail.Contains("skagent-e2e-147", StringComparison.Ordinal);
                Console.WriteLine($"  registered/settled 顺序与字段: {(okLifecycle147 ? "OK" : "FAIL")}");

                var snap147 = registry147.List().FirstOrDefault(s => s.Pid == pid147);
                var okSnapshotFields147 = snap147 is not null && reg147 is not null
                    && snap147.JobId == reg147.JobId && !snap147.Running && snap147.ExitCode == 0;
                Console.WriteLine($"  List 快照带 JobId: {(okSnapshotFields147 ? "OK" : "FAIL")}");

                // 已自然退出的任务再 Stop：不重复结算（首次结算胜出）
                var stopAlready147 = registry147.Stop(pid147);
                Thread.Sleep(100);
                var okFirstWin147 = Events147().Count(e => e.Kind == "settled") == 1
                    && stopAlready147.Contains("已退出", StringComparison.Ordinal);
                Console.WriteLine($"  已退出再停止不重复结算: {(okFirstWin147 ? "OK" : "FAIL")}");

                // 主动停止：只记一次 killed（输出泵不会补一条 exited / 不会误触发完成通知）
                var registry147b = new BackgroundCommandRegistry();
                registries147.Add(registry147b);
                var events147b = new List<BackgroundCommandRegistry.JobEvent>();
                var gate147b = new object();
                registry147b.Lifecycle += e => { lock (gate147b) events147b.Add(e); };
                var sleepy147 = OperatingSystem.IsWindows() ? "ping -n 60 127.0.0.1 > nul" : "sleep 60";
                var start147b = registry147b.Start(sleepy147, temp147, temp147);
                var pid147b = ParsePid(start147b.Message);
                for (var i = 0; i < 100; i++)
                {
                    Thread.Sleep(50);
                    lock (gate147b) if (events147b.Any(e => e.Kind == "registered")) break;
                }
                var stopMsg147b = pid147b > 0 ? registry147b.Stop(pid147b) : "";
                Thread.Sleep(400); // 给输出泵留时间：若它也结算，这里会看到第二条 settled
                BackgroundCommandRegistry.JobEvent[] evs147b;
                lock (gate147b) evs147b = events147b.ToArray();
                var okKilled147 = start147b.Ok
                    && evs147b.Count(e => e.Kind == "registered") == 1
                    && evs147b.Count(e => e.Kind == "settled") == 1
                    && evs147b.First(e => e.Kind == "settled").Outcome == "killed"
                    && stopMsg147b.Contains("已停止", StringComparison.Ordinal);
                Console.WriteLine($"  主动停止记为 killed 且不重复结算: {(okKilled147 ? "OK" : "FAIL")}");

                // 会话收尾：记 teardown（只记录、不当作自然完成）
                var registry147c = new BackgroundCommandRegistry();
                registries147.Add(registry147c);
                var events147c = new List<BackgroundCommandRegistry.JobEvent>();
                var gate147c = new object();
                registry147c.Lifecycle += e => { lock (gate147c) events147c.Add(e); };
                var start147c = registry147c.Start(sleepy147, temp147, temp147);
                var pid147c = ParsePid(start147c.Message);
                for (var i = 0; i < 100; i++)
                {
                    Thread.Sleep(50);
                    lock (gate147c) if (events147c.Any(e => e.Kind == "registered")) break;
                }
                var stopped147c = registry147c.StopAll();
                Thread.Sleep(200);
                BackgroundCommandRegistry.JobEvent[] evs147c;
                lock (gate147c) evs147c = events147c.ToArray();
                var okTeardown147 = start147c.Ok && pid147c > 0 && stopped147c == 1
                    && evs147c.Count(e => e.Kind == "settled") == 1
                    && evs147c.First(e => e.Kind == "settled").Outcome == "teardown";
                Console.WriteLine($"  会话收尾记为 teardown: {(okTeardown147 ? "OK" : "FAIL")}");

                // ③ 会话记录形状：job/registered、job/settled 是元数据；notification 是内容记录
                var store147 = new SessionStore(temp147);
                store147.AppendTurnStart(1, "demo");
                store147.AppendJobRegistered("job-1", 1234, "dotnet build", @"C:\logs\a.log", started147);
                store147.AppendJobSettled("job-1", 1234, "exited", 0, 75000);
                store147.AppendNotification(notice147);
                store147.AppendUser("真实用户消息");
                var lines147 = store147.LoadRawLines();
                string Role147(string line)
                {
                    using var d = JsonDocument.Parse(line);
                    return d.RootElement.TryGetProperty("role", out var r) ? r.GetString() ?? "" : "";
                }
                JsonElement Find147(string role)
                {
                    foreach (var line in lines147)
                    {
                        using var d = JsonDocument.Parse(line);
                        if (d.RootElement.TryGetProperty("role", out var r) && r.GetString() == role)
                            return d.RootElement.Clone();
                    }
                    throw new InvalidOperationException("缺少记录: " + role);
                }
                static string Str147(JsonElement e, string name)
                    => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                static long Long147(JsonElement e, string name)
                    => e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : long.MinValue;
                static int Int147(JsonElement e, string name)
                    => e.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : int.MinValue;

                var regLine147 = Find147("job/registered");
                var setLine147 = Find147("job/settled");
                var notifLine147 = Find147("notification");
                var okRows147 = lines147.Select(Role147).SequenceEqual(
                        new[] { "turn/start", "job/registered", "job/settled", "notification", "user", "session/title" })
                    && Str147(regLine147, "jobId") == "job-1" && Int147(regLine147, "pid") == 1234
                    && Str147(regLine147, "command") == "dotnet build" && Str147(regLine147, "logPath") == @"C:\logs\a.log"
                    && Str147(regLine147, "startedAt").Length > 0
                    && Str147(setLine147, "jobId") == "job-1" && Str147(setLine147, "outcome") == "exited"
                    && Int147(setLine147, "exitCode") == 0 && Long147(setLine147, "durationMs") == 75000
                    && Str147(notifLine147, "content").StartsWith(JobNotifications.Prefix, StringComparison.Ordinal)
                    && SessionStore.IsMetadataRole("job/registered")
                    && SessionStore.IsMetadataRole("job/settled")
                    && !SessionStore.IsMetadataRole("notification");
                Console.WriteLine($"  会话记录形状（job 元数据 / 通知内容）: {(okRows147 ? "OK" : "FAIL")}");

                // /rewind 口径：notification 算内容记录，job 事件行随切割点一并清理
                var trim147 = store147.TrimTrailing(1);
                var afterTrim147 = store147.LoadRawLines().Select(Role147).ToList();
                var trimAgain147 = store147.TrimTrailing(1);
                var afterTrimAgain147 = store147.LoadRawLines().Select(Role147).ToList();
                // 第一次只回退到 user（notification 是内容记录，仍保留）；
                // 第二次回退掉 notification 后，尾部事件行一并清理，只剩 header（对 LoadRawLines 不可见）。
                var okTrim147 = trim147 == 1
                    && afterTrim147.SequenceEqual(new[] { "turn/start", "job/registered", "job/settled", "notification" })
                    && trimAgain147 == 1 && afterTrimAgain147.Count == 0;
                Console.WriteLine($"  回退把通知当内容记录: {(okTrim147 ? "OK" : "FAIL")}");

                // ④ 续聊重建为注入消息（压缩不把通知当用户指令）；复盘与导出有专门渲染
                var store147b = new SessionStore(temp147);
                store147b.AppendUser("请构建项目");
                store147b.AppendNotification(notice147);
                var rebuilt147 = AgentService.BuildResumedHistory(
                    store147b.LoadRawLines(), new ChatMessageContent(AuthorRole.System, "系统提示"));
                var okRebuild147 = rebuilt147.Count == 3
                    && rebuilt147[0].Role == AuthorRole.System
                    && rebuilt147[1].Role == AuthorRole.User && (rebuilt147[1].Content ?? "") == "请构建项目"
                    && rebuilt147[2].Role == AuthorRole.User
                    && (rebuilt147[2].Content ?? "").StartsWith(JobNotifications.Prefix, StringComparison.Ordinal)
                    && rebuilt147[2].IsInjected
                    && AgentService.IsInjectedPrompt(rebuilt147[2])
                    && AgentService.IsInjectedPrompt(notice147); // 文案兜底（续聊后标记不落盘）
                Console.WriteLine($"  续聊重建为注入消息: {(okRebuild147 ? "OK" : "FAIL")}");

                var resumedEntries147 = AgentService.FormatResumedEntries(store147b.LoadRawLines(), 20, out _);
                var okResumeView147 = resumedEntries147.Any(e => e.Contains("[后台通知]", StringComparison.Ordinal));
                Console.WriteLine($"  续聊复盘显示后台通知: {(okResumeView147 ? "OK" : "FAIL")}");

                var store147c = new SessionStore(temp147);
                store147c.AppendUser("请构建项目");
                store147c.AppendJobRegistered("job-2", 2, "build", "log", started147);
                store147c.AppendJobSettled("job-2", 2, "exited", 0, 10);
                store147c.AppendNotification(notice147);
                var exportText147 = SessionExporter.RenderMarkdown(store147c.LoadRawLines(), "e2e147", DateTime.Now);
                var okExport147 = exportText147.Contains("## 后台任务通知", StringComparison.Ordinal)
                    && exportText147.Contains("记录条数：2", StringComparison.Ordinal)
                    && exportText147.Contains(JobNotifications.Prefix, StringComparison.Ordinal)
                    && !exportText147.Contains("job/registered", StringComparison.Ordinal);
                Console.WriteLine($"  导出渲染后台通知（job 事件不计入）: {(okExport147 ? "OK" : "FAIL")}");

                // ⑤ 快照兼容：旧 6 参数构造不传 JobId
                var snapshotLegacy147 = new BackgroundCommandRegistry.Snapshot(7, "cmd", "log", started147, false, 0);
                var snapshotFull147 = new BackgroundCommandRegistry.Snapshot(7, "cmd", "log", started147, true, null, "job-x");
                var okSnapshotCompat147 = snapshotLegacy147.JobId == "" && snapshotFull147.JobId == "job-x";
                Console.WriteLine($"  快照兼容旧构造: {(okSnapshotCompat147 ? "OK" : "FAIL")}");

                var ok147 = okFormat147 && okLifecycle147 && okSnapshotFields147 && okFirstWin147
                    && okKilled147 && okTeardown147 && okRows147 && okTrim147 && okRebuild147
                    && okResumeView147 && okExport147 && okSnapshotCompat147;
                Console.WriteLine($"  【测试 3.147】{(ok147 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                foreach (var registry in registries147)
                {
                    try { registry.StopAll(); } catch { }
                }
                try { Directory.Delete(temp147, recursive: true); } catch { }
            }
        }
    }
}
