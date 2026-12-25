using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent;
using SKAgent.Core;
using SKAgent.Llm;
using SKAgent.Plugins;

// -----------------------------------------------------------------
// 离线用例：测试 3.259 – 3.285。
// 前五条来自会话 20261116-075936，3.264 – 3.267 来自 20261116-122802，
// 3.268 – 3.270 来自 20261116-140646（同一台机器上逆向一个 28MB 的 PE 安装包），
// 3.271 来自 20261116-230022（同一类逆向任务的复现，用户原话「可笑的是询问的时候有含创建定时任务」）：
//   3.259 本机工具链位置该由程序算出来，不该让模型递归遍历磁盘去找；
//   3.260 npm 的 EBADENGINE 被当成「超时」，真正的结论被埋掉；
//   3.261 新建的 .ps1 没有 BOM，PowerShell 5.1 按 GBK 解码中文路径，整步报废；
//   3.262 show_intent 把「总目标」改写成子步骤后，获批计划里主任务就此消失；
//   3.263 无界遍历吐出 7.5MB，截断只留开头，却没说「这条命令的形态就不对」；
//   3.264 grep/glob 只有结果条数上限、没有扫描量上限，一次搜索卡 343 秒；
//   3.265 `where` 查不到就说「没装」，模型遂全盘扫描找那个包；
//   3.266 引擎不匹配的建议断言「根本没装成」，被 npx 缓存里躺着的两份包推翻；
//   3.267 `grep "rea"` 的 58 条命中全是其它单词的子串，看着像结果其实是噪声；
//   3.268 MCP 的 integer 参数被模型写成字符串，服务器 14 次 invalid_request；
//   3.269 同参数同结果连跑 19 次（≈190KB 重复正文），护栏只在第 2 次说了句话；
//   3.270 二进制里的明文没有任何内置工具能看，模型被迫去找没装的 strings/rizin；
//   3.271 rules 里「不涉及业务状态与定时执行者」在排除执行者，却被当成「要新建执行者」弹框；
//   3.272 来自 20261117-100908：任务全绿收尾了，输入框却预填「先解决刚才 run_command 的失败」；
//   3.273 来自 20261117-140403：8 种解包手段全失败，但中间夹着成功调用，最长连续失败只有 2，
//         现有护栏一句都没说——缺的是「换一类思路」而不是「再改一次参数」。
//   3.274 来自同一会话的根因：模型不知道**本机别的项目**早就做过同一件事（同一个文件，SHA256 相同）。
//         跨项目索引把「谁在哪做过什么」记成坐标卡，模型先看索引再摸索。
//   3.275 / 3.276 来自会话 20261117-162111（Web Office）：
//         分类名非法时程序本可直接算出合法名，却让模型再猜一次；
//         压缩失败只留下结论码，原因只在 --debug 日志里，而那次没开 debug。
//   3.280 – 3.283 来自会话 20261120-144004：四次压缩全 502（输出全花在推理上），
//         每次白等 45~53 秒；这些「只回文本」的请求还都白带 70 多个工具的 Schema；
//         同一件事用户改主意后两条结论并存，逼模型反复确认（3.282）；
//         一次文案统一把两个日志文件重写 562/234 次（3.283）。
//   3.285 回到 show_intent 的确认候选：五项里三项是同一处置，只读侦察只是一句空话。
// -----------------------------------------------------------------
partial class Program
{
    static async Task Part17(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        _ = cmdArgs; _ = onlyChat; _ = root; _ = skillsDir;
        if (!onlyPlugin && onlyChat) return;   // 只有对话模式时不跑

        TestToolchainFacts259();
        TestEngineMismatch260();
        TestPowerShellBom261();
        TestObjectiveDrift262();
        TestUnboundedScan263();
        TestScanBudget264();
        TestMissingFromPath265();
        TestEngineAdviceWording266();
        TestShortPatternNoise267();
        TestMcpArgCoercion268();
        TestRepeatDropGeneralized269();
        TestStringsTool270();
        TestScopeNegation271();
        TestSuggestion272();
        TestMindsetNudge273();
        TestProjectIndex274();
        TestCategorySuggestion275();
        TestCompactionFailureReason276();
        await TestNameSuggestion277();
        await TestGitPathEncoding278();
        TestMcpFailureMessage279();
        TestTextOnlyRequest280();
        TestCompactionBreaker281();
        TestDecisionSupersede282();
        TestReplaceSkipsArtifacts283();
        TestSkillRootLazy284();
        TestPlanChoice285();
    }

    // -----------------------------------------------------------------
    // 3.259 本机工具链位置（ToolchainFacts）
    //       前提：产品面向所有机器，不是这一台。所以不能靠「写死这台机器上有什么」，
    //       只能靠三条通用线索（PATH / 环境变量 / 跨平台默认布局）+ 一张
    //       「各生态自述位置」的命令表。下面的断言全部用**假环境 + 假文件系统**，
    //       既不依赖测试机装了什么，也验证了换一台设备同样成立。
    // -----------------------------------------------------------------
    static void TestToolchainFacts259()
    {
        Console.WriteLine("【测试 3.259】工具链位置靠 PATH/环境变量/默认布局推导（换台机器仍然成立）");

        // 假文件系统：只有集合里列出的路径「存在」。目录与文件共用一张表。
        static Func<string, bool> ExistsSet(params string[] paths)
        {
            var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            return p => !string.IsNullOrWhiteSpace(p) && set.Contains(p);
        }

        // ① Windows + node 装在 Program Files（官方安装包的默认布局）：
        //    PATH 上有 node.exe → 据此找到安装目录；全局包在它的 node_modules 下。
        var winEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = @"C:\Windows\system32;C:\Program Files\nodejs",
            ["ProgramFiles"] = @"C:\Program Files",
            ["APPDATA"] = @"C:\Users\t\AppData\Roaming",
            ["LOCALAPPDATA"] = @"C:\Users\t\AppData\Local",
            ["USERPROFILE"] = @"C:\Users\t",
        };
        var winExists = ExistsSet(
            @"C:\Program Files\nodejs",
            @"C:\Program Files\nodejs\node.exe",
            @"C:\Program Files\nodejs\npm.cmd",
            @"C:\Program Files\nodejs\node_modules",
            @"C:\Users\t\AppData\Local\npm-cache",
            @"C:\Users\t\AppData\Local\npm-cache\_npx",
            @"C:\Users\t\.cargo",
            @"C:\Users\t\.cargo\registry",
            @"C:\Users\t\.nuget\packages");
        var win = ToolchainFacts.Build(winEnv, winExists, winExists, windows: true);

        var okWin = win.Executable("node") == @"C:\Program Files\nodejs\node.exe"
            && win.Executable("npm") == @"C:\Program Files\nodejs\npm.cmd"
            && win.Store("npm 全局前缀") == @"C:\Program Files\nodejs"
            && win.Store("npm 全局包目录（`npm ls -g` 看的就是这里）") == @"C:\Program Files\nodejs\node_modules"
            && win.Store("npm 缓存") == @"C:\Users\t\AppData\Local\npm-cache"
            && win.Store("npx 临时安装缓存（`npx -y pkg@latest` 装到这里）") == @"C:\Users\t\AppData\Local\npm-cache\_npx"
            && win.Store("NuGet 包缓存") == @"C:\Users\t\.nuget\packages";

        // ② 同一份逻辑在 Unix 上走另一套默认布局（/usr/local + lib/node_modules + ~/.npm）：
        //    证明它不是「只对 Windows 这台机器成立」的硬编码。
        var unixEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = "/usr/local/bin:/usr/bin",
            ["HOME"] = "/home/t",
        };
        var unixExists = ExistsSet(
            "/usr/local",
            "/usr/local/bin/node",
            "/usr/local/lib/node_modules",
            "/home/t/.npm",
            "/home/t/.npm/_npx",
            "/home/t/.cargo",
            "/home/t/.cargo/registry");
        var unix = ToolchainFacts.Build(unixEnv, unixExists, unixExists, windows: false);

        var okUnix = unix.Executable("node") == "/usr/local/bin/node"
            && unix.Store("npm 全局前缀") == "/usr/local"
            && unix.Store("npm 全局包目录（`npm ls -g` 看的就是这里）") == "/usr/local/lib/node_modules"
            && unix.Store("npm 缓存") == "/home/t/.npm"
            && unix.Store("Cargo registry（crates 源码）") == "/home/t/.cargo/registry";

        // ③ 只报存在的：目录不在假文件系统里就一律不出现（不能把「默认布局」当事实）
        var okOnlyExisting = unix.Store("pnpm 全局包目录") is null
            && unix.Store("Go module 缓存（GOMODCACHE）") is null
            && unix.Store("Gradle 缓存") is null
            && unix.Store("Maven 本地仓库") is null;

        // ④ 换台机器：PATH 上没有 node、也没有任何目录 → Any=false，
        //    但提示**仍然非空**，因为「问工具本人」的命令表与机器无关（这是覆盖新设备的关键）。
        var empty = ToolchainFacts.Build(new Dictionary<string, string>(), _ => false, _ => false, windows: true);
        var emptyText = ToolchainFacts.Format(empty);
        var okEmptyMachine = !empty.Any
            && empty.Tools.Count == 0
            && emptyText.Contains("npm root -g")
            && emptyText.Contains("pnpm store path")
            && emptyText.Contains("go env GOMODCACHE")
            && emptyText.Contains("dotnet --info");

        // ⑤ 用户把包装到别处时，环境变量必须优先采信（这正是「新设备也能问对」的前提）
        var customEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = @"D:\tools\node",
            ["NPM_CONFIG_PREFIX"] = @"D:\npm-global",
            ["NUGET_PACKAGES"] = @"D:\nuget",
            ["GOMODCACHE"] = @"D:\gopath\pkg\mod",
            ["CARGO_HOME"] = @"D:\cargo",
            ["PNPM_HOME"] = @"D:\pnpm",
            ["NPM_CONFIG_CACHE"] = @"D:\npm-cache",
        };
        var customExists = ExistsSet(
            @"D:\npm-global",
            @"D:\npm-global\node_modules",
            @"D:\nuget",
            @"D:\gopath\pkg\mod",
            @"D:\cargo",
            @"D:\cargo\registry",
            @"D:\pnpm",
            @"D:\pnpm\global",
            @"D:\npm-cache",
            @"D:\npm-cache\_npx");
        var custom = ToolchainFacts.Build(customEnv, customExists, customExists, windows: true);

        var okEnvOverride = custom.Store("npm 全局前缀") == @"D:\npm-global"
            && custom.Store("NuGet 包缓存") == @"D:\nuget"
            && custom.Store("Go module 缓存（GOMODCACHE）") == @"D:\gopath\pkg\mod"
            && custom.Store("Cargo registry（crates 源码）") == @"D:\cargo\registry"
            && custom.Store("pnpm 全局包目录") == @"D:\pnpm\global"
            && custom.Store("npm 缓存") == @"D:\npm-cache";

        // ⑥ pnpm 的 store **绝不猜**：它能被配置到任意盘，写一条不存在的路径等于给模型一个新错误答案
        var okNoGuessStore = !emptyText.Contains("pnpm store：")
            && ToolchainFacts.Format(custom).Contains("pnpm store path");   // 只给「去问」的方法

        // ⑦ 版本管理器：同一路径可能指向不同版本，探测到就要提醒（nvm/fnm/volta/asdf/pyenv…）
        var vmEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USERPROFILE"] = @"C:\Users\t",
            ["NVM_HOME"] = @"C:\Users\t\AppData\Roaming\nvm",
            ["PYENV_ROOT"] = @"C:\Users\t\.pyenv",
        };
        var vmExists = ExistsSet(@"C:\Users\t\AppData\Roaming\nvm", @"C:\Users\t\.pyenv");
        var vm = ToolchainFacts.Build(vmEnv, vmExists, vmExists, windows: true);
        var okVersionManager = vm.VersionManagers.Contains("nvm-windows")
            && vm.VersionManagers.Contains("pyenv")
            && ToolchainFacts.Format(vm).Contains("版本管理器");

        // ⑧ 渲染必须写清两件这次事故的关键事实：npx 是免安装用法、禁止无界递归遍历
        var winText = ToolchainFacts.Format(win);
        var okRender = winText.Contains("免安装")
            && winText.Contains(@"C:\Program Files\nodejs\node_modules")
            && winText.Contains("不要做无界递归遍历")
            && !winText.Contains(@"C:\Users\t\.npm")     // 缓存已命中 Windows 布局，不额外编一条 Unix 路径
            && ToolchainFacts.SectionName.Contains("本机工具链");

        // ⑨ PATH 里的变量与 ~ 要展开；展开失败的条目整条跳过
        //    （留着字面量 `%FOO%` 只会在文件系统里空撞，还会把垃圾路径渲染进提示）。
        var winProbed = new List<string>();
        ToolchainFacts.Build(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = @"%SystemRoot%\system32;%NOT_DEFINEDVAR%\x",
                ["SystemRoot"] = @"C:\Windows",
            },
            p => { winProbed.Add(p); return false; }, _ => false, windows: true);
        var unixProbed = new List<string>();
        ToolchainFacts.Build(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = "/opt/bin:~/bin:${SKAGENT_MISSING}/x",
                ["HOME"] = "/home/t",
            },
            p => { unixProbed.Add(p); return false; }, _ => false, windows: false);

        var okExpand = winProbed.Any(p => p.StartsWith(@"C:\Windows\system32\",
                          StringComparison.OrdinalIgnoreCase))
            && unixProbed.Any(p => p.StartsWith("/home/t/bin/", StringComparison.Ordinal))
            && winProbed.All(p => !p.Contains('%'))
            && unixProbed.All(p => !p.Contains('$') && !p.Contains('~'));

        // ⑩ 启动开销：真正在**本机**跑一遍（PATH 扫描 + 几十次 stat）。绝不能起进程——
        //    9 个版本探测进程实测 6.2 秒，那是每次开窗都要付的钱。这里给 500ms 的宽松上限，
        //    真实开销是几十毫秒；超过它说明有人偷偷加了子进程或全盘遍历。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var realText = ToolchainFacts.BuildCurrent();
        sw.Stop();
        var okFast = sw.ElapsedMilliseconds < 500 && realText.Length > 0;

        Console.WriteLine($"  Windows 官方布局推导: {(okWin ? "OK" : "FAIL")}");
        Console.WriteLine($"  Unix 布局同样成立: {(okUnix ? "OK" : "FAIL")}");
        Console.WriteLine($"  只报存在的目录: {(okOnlyExisting ? "OK" : "FAIL")}");
        Console.WriteLine($"  空机器仍给自述命令: {(okEmptyMachine ? "OK" : "FAIL")}");
        Console.WriteLine($"  环境变量优先（装到别处）: {(okEnvOverride ? "OK" : "FAIL")}");
        Console.WriteLine($"  pnpm store 不猜: {(okNoGuessStore ? "OK" : "FAIL")}");
        Console.WriteLine($"  版本管理器识别: {(okVersionManager ? "OK" : "FAIL")}");
        Console.WriteLine($"  渲染含免安装/禁止遍历: {(okRender ? "OK" : "FAIL")}");
        Console.WriteLine($"  PATH 变量与 ~ 展开: {(okExpand ? "OK" : "FAIL")}");
        Console.WriteLine($"  本机真实探测 <500ms（零进程）: {(okFast ? "OK" : "FAIL")}  ({sw.ElapsedMilliseconds}ms)");

        var ok259 = okWin && okUnix && okOnlyExisting && okEmptyMachine && okEnvOverride
            && okNoGuessStore && okVersionManager && okRender && okExpand && okFast;
        Console.WriteLine($"  【测试 3.259】{(ok259 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.260 npm 引擎不匹配（EBADENGINE）
    // -----------------------------------------------------------------
    static void TestEngineMismatch260()
    {
        Console.WriteLine("【测试 3.260】npm 引擎不匹配（EBADENGINE 优先于超时，结论是「别去找它装在哪」）");

        // ① 真实原文（会话 20261116-075936 第 2 轮 `npx -y rea-agents@latest --help` 超时前输出）
        var real = "错误: 命令执行超时（180000ms），已终止进程树\n命令: npx -y rea-agents@latest --help\n"
                 + "最近输出（超时前）:\nnpm warn EBADENGINE Unsupported engine {\n"
                 + "npm warn EBADENGINE   package: 'rea-agents@6.9.0',\n"
                 + "npm warn EBADENGINE   required: { node: '^22.23.4 || ^24.22.1 || >=26.12.1' },\n"
                 + "npm warn EBADENGINE   current: { node: 'v22.18.0', npm: '10.9.3' }\n"
                 + "npm warn EBADENGINE }";

        var advice = FailureHint.For(real);
        var okPriority = advice is not null
            && advice.Contains("引擎不匹配")                 // 不是「调大 timeoutMs」
            && !advice.Contains("timeoutMs");

        // ② 解析出的三元组要对（包名 / 要求 / 本机），且原文里的关键版本号必须原样出现
        var parsed = FailureHint.FindEngineMismatch(real);
        var okParse = parsed is { Package: "rea-agents@6.9.0", Current: "v22.18.0" }
            && parsed.Required is { } req && req.Contains("^22.23.4");

        // ③ 建议里必须写明「别去找它装在哪」——这是这次事故的核心错误动作。
        //    但**不能**断言「根本没装成」：第二场会话 20261116-122802 里 npx 缓存中躺着两份
        //    已下载的包，那句断言被事实推翻，模型只能自己在正文里更正（见 3.266）。
        var okAction = advice is not null
            && !advice.Contains("根本没装成")
            && advice.Contains("结论不依赖它装没装")
            && advice.Contains("不要再")
            && advice.Contains("升") && advice.Contains("Node");

        // ④ 不误报：「Unsupported engine」字样出现在正常日志里、或根本没这段，都不给建议
        var okNoFalsePositive = FailureHint.FindEngineMismatch("安装完成") is null
            && FailureHint.FindEngineMismatch(null) is null
            && FailureHint.For("退出码: 0\n标准输出:\nhello") is null;

        // ⑤ yarn 的文案也要认（The engine "node" is incompatible…）
        var yarn = "error rea-agents@6.9.0: The engine \"node\" is incompatible with this module. "
                 + "Expected version \">=22.23.4\". Got \"22.18.0\"";
        var yarnParsed = FailureHint.FindEngineMismatch(yarn);
        var okYarn = yarnParsed is { Required: ">=22.23.4", Current: "22.18.0" }
            && yarnParsed.Package == "rea-agents@6.9.0";

        Console.WriteLine($"  EBADENGINE 优先于超时: {(okPriority ? "OK" : "FAIL")}");
        Console.WriteLine($"  解析包名/要求/本机版本: {(okParse ? "OK" : "FAIL")}");
        Console.WriteLine($"  指向「别去找」且不断言没装: {(okAction ? "OK" : "FAIL")}");
        Console.WriteLine($"  正常输出不误报: {(okNoFalsePositive ? "OK" : "FAIL")}");
        Console.WriteLine($"  yarn 文案同样识别: {(okYarn ? "OK" : "FAIL")}");

        var ok260 = okPriority && okParse && okAction && okNoFalsePositive && okYarn;
        Console.WriteLine($"  【测试 3.260】{(ok260 ? "全部 OK" : "存在失败项")}\n");
        if (!ok260 && advice is not null)
            Console.WriteLine($"    实际建议: {advice.ReplaceLineEndings(" | ")}");
    }

    // -----------------------------------------------------------------
    // 3.261 新建 PowerShell 脚本带 BOM
    // -----------------------------------------------------------------
    static void TestPowerShellBom261()
    {
        Console.WriteLine("【测试 3.261】新建 .ps1/.psm1 写 UTF-8 BOM（PS 5.1 才不会按 GBK 解码中文）");

        // ① 编码选择是纯函数：.ps1/.psm1 带 BOM，其它扩展名不带，大小写不敏感
        var okSelect = FileSystemPlugin.EncodingForNewFile("a\\probe_exe.ps1").GetPreamble().Length == 3
            && FileSystemPlugin.EncodingForNewFile("a\\mod.PSM1").GetPreamble().Length == 3
            && FileSystemPlugin.EncodingForNewFile("a\\run.bat").GetPreamble().Length == 0
            && FileSystemPlugin.EncodingForNewFile("a\\x.txt").GetPreamble().Length == 0
            && FileSystemPlugin.EncodingForNewFile("a\\y.py").GetPreamble().Length == 0;

        // ② 真的写盘：新建的 .ps1 前三字节必须是 EF BB BF，且正文能原样读回（中文路径不丢）
        var dir = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_PsBom_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var fs = new FileSystemPlugin(dir, approveChanges: false);
            const string body = "$p = 'E:\\…\\解压双击运行，用户名admin ,密码 1234 (10.12.108).EXE'\n\"LEN=\" + $p.Length";
            fs.WriteFile("probe_exe.ps1", body);

            var bytes = File.ReadAllBytes(Path.Combine(dir, "probe_exe.ps1"));
            var hasBom = bytes.Length > 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

            // ③ 覆盖已有「无 BOM 的 UTF-8 .ps1」也要补上 BOM（旧文件是坏的那种也要修好）
            File.WriteAllText(Path.Combine(dir, "old.ps1"), "$x = '旧内容'", new UTF8Encoding(false));
            fs.WriteFile("old.ps1", "$x = '新内容'");
            var oldBytes = File.ReadAllBytes(Path.Combine(dir, "old.ps1"));
            var oldFixed = oldBytes[0] == 0xEF && oldBytes[1] == 0xBB && oldBytes[2] == 0xBF;

            // ④ 已有 BOM 的文件保持带 BOM（不重复插入第二个）
            fs.WriteFile("old.ps1", "$x = '再改一次'");
            var againBytes = File.ReadAllBytes(Path.Combine(dir, "old.ps1"));
            var singleBom = againBytes[0] == 0xEF && againBytes[1] == 0xBB && againBytes[2] == 0xBF
                && againBytes[3] != 0xEF;

            // ⑤ GBK 的 .ps1 不被强改成 UTF-8-BOM：作者刻意用 GBK 时，报错路径是 ANSI 而不是 BOM
            var gbk = Encoding.GetEncoding("GBK");
            File.WriteAllText(Path.Combine(dir, "gbk.ps1"), "$x = '旧'", gbk);
            fs.WriteFile("gbk.ps1", "$x = '新'");
            var gbkBytes = File.ReadAllBytes(Path.Combine(dir, "gbk.ps1"));
            var gbkKept = gbkBytes[0] != 0xEF && gbkBytes.AsSpan().SequenceEqual(gbk.GetBytes("$x = '新'"));

            // ⑥ 非 .ps1 仍是无 BOM（回归：不能把所有新文件都加上 BOM）
            fs.WriteFile("note.txt", "中文内容");
            var txtBytes = File.ReadAllBytes(Path.Combine(dir, "note.txt"));
            var txtNoBom = txtBytes[0] != 0xEF;

            Console.WriteLine($"  .ps1/.psm1 带 BOM（其它不带）: {(okSelect ? "OK" : "FAIL")}");
            Console.WriteLine($"  新建 .ps1 前三字节 EF BB BF: {(hasBom ? "OK" : "FAIL")}");
            Console.WriteLine($"  中文正文原样可读: {(text == body ? "OK" : "FAIL")}");
            Console.WriteLine($"  无 BOM 的旧 .ps1 覆盖时补齐: {(oldFixed ? "OK" : "FAIL")}");
            Console.WriteLine($"  已有 BOM 不重复插入: {(singleBom ? "OK" : "FAIL")}");
            Console.WriteLine($"  GBK .ps1 不被强转: {(gbkKept ? "OK" : "FAIL")}");
            Console.WriteLine($"  非 ps1 仍无 BOM: {(txtNoBom ? "OK" : "FAIL")}");

            var ok261 = okSelect && hasBom && text == body && oldFixed && singleBom && gbkKept && txtNoBom;
            Console.WriteLine($"  【测试 3.261】{(ok261 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.262 show_intent 不得把总目标丢成子步骤
    // -----------------------------------------------------------------
    static void TestObjectiveDrift262()
    {
        Console.WriteLine("【测试 3.262】show_intent 保留会话总目标（子步骤覆盖不掉主任务）");

        const string objective = "使用 rea-agents（REA 逆向工程 CLI/MCP 工具）对项目根目录的 EXE 做逆向分析，弄清它用什么打包、内含哪些功能与配置";
        const string drifted = "先把 rea 在本机的实际安装位置找出来，只做定位，不做别的";

        // ① 纯函数：这次会话的真实两句，必须判成跑偏（「逆向」「EXE」等概念整段消失）
        var okDrift = ObjectiveKeywords.IsDrifted(objective, drifted);

        // ② 正常细化不能误报：「给客户列表加跟进」→「实现跟进入口」这类做法变更
        var okNoFalse = !ObjectiveKeywords.IsDrifted("给客户列表加跟进", "实现跟进入口与状态字段")
            && !ObjectiveKeywords.IsDrifted("修复登录页报错", "修复登录页报错：补空值判断")   // 原样保留
            && !ObjectiveKeywords.IsDrifted("", drifted)
            && !ObjectiveKeywords.IsDrifted(objective, objective);   // 完全一致

        // ③ 提示文案：点出丢了哪个概念，但**不得**要求模型返工重述计划。
        //    实测会话 20261120-144004：旧文案在用户已批准后才追加「请把本次计划重新表述成…再继续」，
        //    15 次 show_intent 里 12 次触发，模型每次先返工再干活。提醒应当在用户选择**之前**打印，
        //    内容只讲「这版计划可能只覆盖了总目标的一部分」。
        var note = IntentionPlugin.ObjectiveDriftNote(objective, drifted);
        var okNote = note is not null
            && note.Contains("总目标")
            && note.Contains("逆向")                    // 点出丢了哪个概念
            && !note.Contains("重新表述")               // 不再要求返工
            && !note.Contains("再继续");

        // ④ 决策簿：第一次记下的总目标不被后续子步骤覆盖
        var log = new DecisionLog();
        log.RecordObjective(objective);
        log.RecordObjective(drifted);                  // 后续计划把目标写窄了
        var okObjectiveKept = log.SessionObjective == objective;

        // ⑤ 记录计划时带上总目标：计划里同时有「总目标」与「当前步骤」
        var log2 = new DecisionLog();
        log2.RecordObjective(objective);
        log2.RecordPlan(drifted, "1. 扫 npx 缓存 2. 核对 PATH", log2.SessionObjective);
        var plan = log2.CurrentPlan!;
        var okPlanCarries = plan.Objective.Contains("逆向")
            && plan.Understanding.Contains("定位");

        // ⑥ 摘要块与会话回放都保留两段；旧格式（只有「- 目标：」）仍能读回
        var block = DecisionLog.FormatPlanBlock(plan);
        var roundTrip = DecisionLog.ParsePlanBlock(block);
        var oldFormat = DecisionLog.ParsePlanBlock("<current-plan>\n- 目标：旧目标\n- 计划：1.甲\n</current-plan>");
        var okRoundTrip = block.Contains("- 总目标：") && block.Contains("- 当前步骤：")
            && roundTrip is { } rt && rt.Objective == plan.Objective && rt.Understanding == plan.Understanding
            && oldFormat is { } old && old.Objective == "旧目标" && old.Understanding == "旧目标";

        // ⑦ 会话行回放：带 objective 的行读得回；老行（无 objective 键）退回 understanding
        var lines = new List<string>
        {
            new System.Text.Json.Nodes.JsonObject
            {
                ["role"] = "plan", ["objective"] = objective, ["understanding"] = drifted, ["plan"] = "1.甲",
            }.ToJsonString(),
        };
        var replayed = DecisionLog.ParsePlanFromLines(lines);
        var okReplay = replayed is { } rp && rp.Objective.Contains("逆向") && rp.Understanding.Contains("定位");

        var legacyLine = new System.Text.Json.Nodes.JsonObject
        {
            ["role"] = "plan", ["understanding"] = "旧目标", ["plan"] = "1.甲",
        }.ToJsonString();
        var legacy = DecisionLog.ParsePlanFromLines([legacyLine]);
        var okLegacy = legacy is { } lg && lg.Objective == "旧目标";

        // ⑧ 意图树：总目标与当前目标不同时单独列一行；相同时不重复打两遍。
        //    宽度给足（200）免得断言被折行切断——这里测的是「有没有这一行」，不是折行。
        var tree = IntentionPlugin.RenderIntent(drifted, "", "", "1.甲", 200, objective);
        var treeSame = IntentionPlugin.RenderIntent(objective, "", "", "1.甲", 200, objective);
        var okTree = tree.Contains("总目标") && tree.Contains("逆向")
            && !treeSame.Contains("总目标");

        Console.WriteLine($"  判出目标被窄化: {(okDrift ? "OK" : "FAIL")}");
        Console.WriteLine($"  正常细化不误报: {(okNoFalse ? "OK" : "FAIL")}");
        Console.WriteLine($"  提示点出缺失概念且不要求返工: {(okNote ? "OK" : "FAIL")}");
        Console.WriteLine($"  总目标不被子步骤覆盖: {(okObjectiveKept ? "OK" : "FAIL")}");
        Console.WriteLine($"  获批计划带两段目标: {(okPlanCarries ? "OK" : "FAIL")}");
        Console.WriteLine($"  摘要块往返（含旧格式）: {(okRoundTrip ? "OK" : "FAIL")}");
        Console.WriteLine($"  会话行回放（含旧行）: {(okReplay && okLegacy ? "OK" : "FAIL")}");
        Console.WriteLine($"  意图树单列总目标: {(okTree ? "OK" : "FAIL")}");

        var ok262 = okDrift && okNoFalse && okNote && okObjectiveKept && okPlanCarries
            && okRoundTrip && okReplay && okLegacy && okTree;
        Console.WriteLine($"  【测试 3.262】{(ok262 ? "全部 OK" : "存在失败项")}\n");
        if (!ok262)
            Console.WriteLine($"    缺失关键词: {ObjectiveKeywords.Describe(ObjectiveKeywords.Missing(objective, drifted))}");
    }

    // -----------------------------------------------------------------
    // 3.263 无界遍历 / 输出规模异常 的诊断
    // -----------------------------------------------------------------
    static void TestUnboundedScan263()
    {
        Console.WriteLine("【测试 3.263】输出规模异常要给出「这条命令不该这么写」的诊断（含递归写在脚本里的情况）");

        var spill = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Unbounded_" + Guid.NewGuid().ToString("N"));
        try
        {
            // ① 真实形态：命令行里就看得到的递归 + 7.5MB 输出
            var big = new string('x', 7_000_000);
            var scanned = CommandPlugin.LimitOutput("powershell -Command \"Get-ChildItem -Recurse -Depth 6 $env:USERPROFILE\"",
                big, spill);
            var okScan = scanned.Contains("无界遍历")
                && scanned.Contains("where")
                && scanned.Contains("本机工具链")
                && scanned.Contains("grep");

            // ② **本次事故的真实形态**：递归写在脚本文件里，命令行只有 `-File xxx.ps1`。
            //    只按命令文字判断会正好漏掉要拦的那种情况——所以超大到 1MB 以上时照样要给诊断。
            var viaScript = CommandPlugin.LimitOutput("powershell -File .agent-tmp/find_rea3.ps1", big, spill);
            var okScript = viaScript.Contains("输出规模异常")
                && viaScript.Contains("脚本")
                && viaScript.Contains("grep")
                && !viaScript.Contains("无界遍历");   // 不确定是遍历，就不要断言它是

            // ③ 同样大的输出、命令也是普通构建 → 形态不可见时按规模给「别整篇读」的建议
            var build = CommandPlugin.LimitOutput("dotnet build", big, spill);
            var okBuild = build.Contains("输出规模异常") && build.Contains("grep");

            // ④ 正常量级的输出（几百 KB 的构建日志）→ 不劝
            var okMid = !CommandPlugin.LimitOutput("dotnet build -v detailed", new string('y', 400 * 1024), spill)
                .Contains("输出规模异常");

            // ⑤ 递归命令但输出不大 → 不劝（小范围递归是正常用法）
            var okSmall = !CommandPlugin.LimitOutput("Get-ChildItem -Recurse src", new string('z', 100_000), spill)
                .Contains("输出规模异常");

            // ⑥ 各种递归形态都认得；普通命令不中
            var okDetect = CommandPlugin.LooksUnboundedScan("Get-ChildItem -Recurse $env:USERPROFILE")
                && CommandPlugin.LooksUnboundedScan("dir /s /b C:\\")
                && CommandPlugin.LooksUnboundedScan("Get-ChildItem -Depth 6 $HOME")
                && CommandPlugin.LooksUnboundedScan("find / -name '*.so'")
                && CommandPlugin.LooksUnboundedScan("[IO.Directory]::GetFiles('C:\\', '*', 'AllDirectories')")
                && CommandPlugin.LooksUnboundedScan("rg --files")
                && !CommandPlugin.LooksUnboundedScan("where node")
                && !CommandPlugin.LooksUnboundedScan("npm root -g")
                && !CommandPlugin.LooksUnboundedScan("rg --files -g '*.cs'")   // 有 -g 收窄
                && !CommandPlugin.LooksUnboundedScan(null!);   // 空命令（防御：真跑不到这里）

            // ⑦ 原有截断提示仍在（不能因为加诊断就把它挤掉）
            var okKeep = scanned.Contains("输出已截断") && scanned.Contains("完整输出已保存到");

            Console.WriteLine($"  7MB 递归遍历判为无界遍历: {(okScan ? "OK" : "FAIL")}");
            Console.WriteLine($"  递归藏在脚本里也给诊断: {(okScript ? "OK" : "FAIL")}");
            Console.WriteLine($"  普通命令超 1MB 也给诊断: {(okBuild ? "OK" : "FAIL")}");
            Console.WriteLine($"  几百 KB 构建日志不劝: {(okMid ? "OK" : "FAIL")}");
            Console.WriteLine($"  小范围递归不劝: {(okSmall ? "OK" : "FAIL")}");
            Console.WriteLine($"  递归形态识别: {(okDetect ? "OK" : "FAIL")}");
            Console.WriteLine($"  原截断提示保留: {(okKeep ? "OK" : "FAIL")}");

            var ok263 = okScan && okScript && okBuild && okMid && okSmall && okDetect && okKeep;
            Console.WriteLine($"  【测试 3.263】{(ok263 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { if (Directory.Exists(spill)) Directory.Delete(spill, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.264 grep / glob 必须有扫描量上限
    //       事故：grep("rea-agents", path="C:\Users\<用户名>") 一声不响搜了 216,959 个文件、
    //       耗时 343 秒，返回的 200 条命中全是 Notepad++ 备份与 npm 调试日志；用户只能打字问
    //       「还在开发吗」。此前只有 maxResults（结果条数）上限，扫描量完全不封顶。
    // -----------------------------------------------------------------
    static void TestScanBudget264()
    {
        Console.WriteLine("【测试 3.264】grep/glob 有扫描量上限（不是结果条数上限），中止时说明结果不完整");

        var root = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_ScanBudget_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // 造 40 个文件 + 若干子目录：条目数远大于将要给的预算，中止路径一定能触发
            for (var d = 0; d < 4; d++)
            {
                var sub = Path.Combine(root, "d" + d);
                Directory.CreateDirectory(sub);
                for (var i = 0; i < 10; i++)
                    File.WriteAllText(Path.Combine(sub, $"f{i}.txt"), "needle\n");
            }

            // ① 预算对象本身：条目到顶就停、并记得停在第几个
            var tiny = new ScanBudget(maxEntries: 5, maxMilliseconds: 60_000);
            var taken = 0;
            while (tiny.TryTake()) taken++;
            var okBudgetCount = taken == 5 && tiny.Stopped && !tiny.StoppedByTime
                && tiny.Describe().Contains("上限 5") && tiny.Describe().Contains("5 个文件/目录");

            // ② 墙钟上限同样生效（条目远没到顶，但表走到了）
            var slow = new ScanBudget(maxEntries: 100_000, maxMilliseconds: 1);
            Thread.Sleep(20);   // 第 64 个条目时才看表，先让表确定超过 1ms
            var slowTaken = 0;
            while (slow.TryTake() && slowTaken < 1000) slowTaken++;
            var okBudgetTime = slow.StoppedByTime && slow.Describe().Contains("ms");

            // ③ grep：预算被替换成极小值时必须中止并明确说「结果不完整」
            var fs = new FileSystemPlugin(root, approveChanges: false);
            var grepText = fs.GrepWithBudget("needle", budgetEntries: 6);
            var okGrepAbort = grepText.Contains("扫描已中止")
                && grepText.Contains("不完整")
                && grepText.Contains("上限")
                && grepText.Contains("glob")           // 给出收窄的下一步
                && grepText.Contains("本机工具链");

            // ④ 中止时**不能**只说「未找到匹配」——那会被读成「全盘都没有」
            var missText = fs.GrepWithBudget("根本不存在XYZ", budgetEntries: 6);
            var okMissNotSilent = missText.Contains("未找到匹配")
                && missText.Contains("扫描已中止")
                && missText.Contains("不完整");

            // ⑤ glob 同样中止并带上 note（JSON 的 note 字段）
            var globText = fs.GlobWithBudget("**/*.txt", budgetEntries: 6);
            var okGlobAbort = globText.Contains("\"note\"")
                && globText.Contains("扫描已中止")
                && globText.Contains("不完整");

            // ⑥ 正常预算下不出现中止文案（回归：别把提示变成常态噪音）。
            //    40 个文件远小于默认 5 万，用默认路径走一遍。换个 path 以避开重复搜索去重。
            var normal = fs.Grep("needle", path: "d1");
            var okNormalQuiet = normal.Contains("共 10 条匹配") && !normal.Contains("扫描已中止");

            // ⑦ 单文件模式不记账：path 指向一个文件时，无论预算多小都必须给出结果
            var single = fs.GrepWithBudget("needle", budgetEntries: 1, path: "d0/f0.txt");
            var okSingleUnaffected = single.Contains("共 1 条匹配") && !single.Contains("扫描已中止");

            // ⑧ 默认预算下 repo_overview / replace_in_files 照常工作，且不会无故带上中止文案
            var overview = fs.RepoOverview();
            var okOverviewQuiet = overview.Contains("项目概览") && !overview.Contains("扫描已中止");

            var replacePreview = fs.ReplaceInFiles("needle", "haystack", path: "d2", dryRun: true);
            var okReplaceQuiet = replacePreview.Contains("批量替换") && !replacePreview.Contains("扫描已中止");

            // ⑨ replace_in_files 的写入模式遇到预算中止必须**拒绝写盘**（半成品写入无法撤回）。
            //    预算给到「能扫出一批命中、但走不完全部」的量级，才会进到写盘前的这道闸。
            var blocked = fs.ReplaceInFilesWithBudget("needle", "haystack", budgetEntries: 20, dryRun: false);
            var okReplaceBlocksWrite = blocked.Contains("未修改任何文件")
                && blocked.Contains("扫描已中止")
                && blocked.Contains("dryRun=true");

            Console.WriteLine($"  条目预算到顶即停: {(okBudgetCount ? "OK" : "FAIL")}");
            Console.WriteLine($"  墙钟预算同样生效: {(okBudgetTime ? "OK" : "FAIL")}");
            Console.WriteLine($"  grep 中止并说结果不完整: {(okGrepAbort ? "OK" : "FAIL")}");
            Console.WriteLine($"  未命中也不静默: {(okMissNotSilent ? "OK" : "FAIL")}");
            Console.WriteLine($"  glob 中止带 note: {(okGlobAbort ? "OK" : "FAIL")}");
            Console.WriteLine($"  正常预算不出现中止文案: {(okNormalQuiet ? "OK" : "FAIL")}");
            Console.WriteLine($"  单文件模式不受预算影响: {(okSingleUnaffected ? "OK" : "FAIL")}");
            Console.WriteLine($"  repo_overview / replace 正常预算不出现中止文案: {(okOverviewQuiet && okReplaceQuiet ? "OK" : "FAIL")}");
            Console.WriteLine($"  预算中止时批量替换拒绝写盘: {(okReplaceBlocksWrite ? "OK" : "FAIL")}");

            var ok264 = okBudgetCount && okBudgetTime && okGrepAbort && okMissNotSilent
                && okGlobAbort && okNormalQuiet && okSingleUnaffected
                && okOverviewQuiet && okReplaceQuiet && okReplaceBlocksWrite;
            Console.WriteLine($"  【测试 3.264】{(ok264 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.265 `where` 查不到 ≠ 没装
    //       事故：where rea / rea-agents / rea.cmd 全空之后，模型扫了 C:\Users\<用户名>
    //       与 E:\ 全盘（113 秒），又 grep 了 21 万个文件（343 秒）——而 npm 的包本来就不一定
    //       提供全局命令，直接 npx 试跑一次才是第一步。
    // -----------------------------------------------------------------
    static void TestMissingFromPath265()
    {
        Console.WriteLine("【测试 3.265】`where` 查不到时给出包管理器出路（不鼓励全盘扫描）");

        // ① 真实原文：`where rea & where rea-agents & …` 五条全空
        const string real = "退出码: 1\n错误输出:\n信息: 用提供的模式无法找到文件。\n"
                          + "信息: 用提供的模式无法找到文件。\n信息: 用提供的模式无法找到文件。";
        var advice = FailureHint.For(real);
        var okAdvice = advice is not null
            && advice.Contains("不等于「没装」")
            && advice.Contains("npx -y")
            && advice.Contains("不要")
            && advice.Contains("遍历磁盘")
            && advice.Contains("本机工具链");

        // ② 英文文案（PowerShell 的 where 输出）同样认
        var en = FailureHint.For("INFO: Could not find files for the given pattern(s).");
        var okEnglish = en is not null && en.Contains("npx -y") && en.Contains("遍历");

        // ③ 不误报：正常输出里带这句话（比如 cat 一个日志）时才需要——交给 ToolFailure 判定，
        //    这里只验证 For() 本身不凭空给建议
        var okNoFalse = FailureHint.For("退出码: 0\n标准输出:\nhello") is null;

        // ④ 「命令不存在」的专用建议仍然优先于这条（python/adb/PowerShell cmdlet 各有各的出路）
        var python = FailureHint.For("'python' 不是内部或外部命令，也不是可运行的程序");
        var okSpecificWins = python is not null && python.Contains("py -3") && !python.Contains("npx -y");

        Console.WriteLine($"  where 全空给 npx 出路: {(okAdvice ? "OK" : "FAIL")}");
        Console.WriteLine($"  英文文案同样识别: {(okEnglish ? "OK" : "FAIL")}");
        Console.WriteLine($"  正常输出不给建议: {(okNoFalse ? "OK" : "FAIL")}");
        Console.WriteLine($"  具体命令的专用建议优先: {(okSpecificWins ? "OK" : "FAIL")}");

        var ok265 = okAdvice && okEnglish && okNoFalse && okSpecificWins;
        Console.WriteLine($"  【测试 3.265】{(ok265 ? "全部 OK" : "存在失败项")}\n");
        if (!ok265 && advice is not null)
            Console.WriteLine($"    实际建议: {advice.ReplaceLineEndings(" | ")}");
    }

    // -----------------------------------------------------------------
    // 3.266 引擎不匹配的建议不能断言「根本没装成」
    //       事实：npx 缓存里躺着 rea-agents 6.8.0 / 6.9.0 两份，用户也确实跑过 setup；
    //       只是每次启动都撞同一道版本检查。断言「没装」把只读侦察变成了被禁止的动作。
    // -----------------------------------------------------------------
    static void TestEngineAdviceWording266()
    {
        Console.WriteLine("【测试 3.266】引擎不匹配的建议说「能不能用」，不断言「在不在」");

        const string real = "npm warn EBADENGINE Unsupported engine {\n"
                          + "npm warn EBADENGINE   package: 'rea-agents@6.9.0',\n"
                          + "npm warn EBADENGINE   required: { node: '^22.23.4 || ^24.22.1 || >=26.12.1' },\n"
                          + "npm warn EBADENGINE   current: { node: 'v22.18.0', npm: '10.9.3' }\n"
                          + "npm warn EBADENGINE }";
        var advice = FailureHint.EngineMismatchAdvice(FailureHint.FindEngineMismatch(real)!);

        // ① 不再断言「没装成 / 缓存里也没有」——这两句在实测里都被推翻
        var okNoAssertion = !advice.Contains("根本没装成")
            && !advice.Contains("也不会有可用的");

        // ② 结论改成「装没装都跑不起来」，并给出正确动作
        var okWording = advice.Contains("结论不依赖它装没装")
            && advice.Contains("每次启动仍会被同一道版本检查挡住")
            && advice.Contains("不要再 `where`");

        // ③ 仍要保留三条出路，且第二条换成「用满足要求的版本临时跑」（不是「装个旧版」）
        var okOutlets = advice.Contains("升级 Node")
            && advice.Contains("nvm use")
            && advice.Contains("换等价的本机手段");

        // ④ 原文的版本号必须原样出现（模型据此决定升到哪个版本）
        var okVersions = advice.Contains("^22.23.4") && advice.Contains("v22.18.0");

        Console.WriteLine($"  不断言「没装成」: {(okNoAssertion ? "OK" : "FAIL")}");
        Console.WriteLine($"  改成「装没装都跑不起来」: {(okWording ? "OK" : "FAIL")}");
        Console.WriteLine($"  三条出路保留: {(okOutlets ? "OK" : "FAIL")}");
        Console.WriteLine($"  版本号原样出现: {(okVersions ? "OK" : "FAIL")}");

        var ok266 = okNoAssertion && okWording && okOutlets && okVersions;
        Console.WriteLine($"  【测试 3.266】{(ok266 ? "全部 OK" : "存在失败项")}\n");
        if (!ok266) Console.WriteLine($"    实际建议: {advice.ReplaceLineEndings(" | ")}");
    }

    // -----------------------------------------------------------------
    // 3.267 短模式的子串误命中
    //       事故：grep("rea", path=用户主目录) 命中 58 条，逐条是 cacheReadInputTokens /
    //       reactVulnerabilityCache——看着像「查到了」，实际零信息。
    // -----------------------------------------------------------------
    static void TestShortPatternNoise267()
    {
        Console.WriteLine("【测试 3.267】grep 模式过短时的子串误命中要指出来");

        // ① 真实形态：3 个字符、58 条命中 → 警告
        var noise = FileSystemPlugin.ShortPatternNoise("rea", 58);
        var okAsk = noise.Contains("「rea」")
            && noise.Contains("子串")
            && noise.Contains("\\brea\\b")        // 给出可执行的改法
            && noise.Contains("更长的特征词")
            // 插值占位符必须已经替换：漏写 $ 会让模型看到字面的 {p}（本轮就这么错过一次）
            && !noise.Contains("{p}");

        // ② 命中不多 → 不劝（58 条以上才是「看着像结果」的量）
        var okFew = FileSystemPlugin.ShortPatternNoise("rea", 12) == "";

        // ③ 模式够长 → 不劝（4 个字符以上，子串误命中的风险大幅下降）
        var okLong = FileSystemPlugin.ShortPatternNoise("rea-", 500) == ""
            && FileSystemPlugin.ShortPatternNoise("react", 500) == ""
            && FileSystemPlugin.ShortPatternNoise("rea-agents", 500) == "";

        // ④ 已经写了正则元字符 → 不劝（模型已经在做精确匹配，再说「加边界」是废话）
        var okRegex = FileSystemPlugin.ShortPatternNoise("\\brea\\b", 500) == ""
            && FileSystemPlugin.ShortPatternNoise("^r.", 500) == "";

        // ⑤ 空模式 / null 不炸
        var okNull = FileSystemPlugin.ShortPatternNoise(null, 500) == ""
            && FileSystemPlugin.ShortPatternNoise("", 500) == "";

        Console.WriteLine($"  3 字符 58 条命中给提醒: {(okAsk ? "OK" : "FAIL")}");
        Console.WriteLine($"  命中不多不劝: {(okFew ? "OK" : "FAIL")}");
        Console.WriteLine($"  模式够长不劝: {(okLong ? "OK" : "FAIL")}");
        Console.WriteLine($"  已用正则不劝: {(okRegex ? "OK" : "FAIL")}");
        Console.WriteLine($"  空模式不炸: {(okNull ? "OK" : "FAIL")}");

        var ok267 = okAsk && okFew && okLong && okRegex && okNull;
        Console.WriteLine($"  【测试 3.267】{(ok267 ? "全部 OK" : "存在失败项")}\n");
        if (!ok267) Console.WriteLine($"    实际文案: {noise.ReplaceLineEndings(" | ")}");
    }

    // -----------------------------------------------------------------
    // 3.268 MCP 参数按服务器声明的 inputSchema 还原类型
    //       来历：会话 20261116-140646，模型给 inspect_pe_imports 传了
    //       {"max_dlls":"200"}（字符串），服务器严格校验直接回
    //       invalid_request / expected number, received string。34 次调用里 14 次这么失败，
    //       模型唯一的反应是「换个数字再试」。根因是 OpenAiWire.ParseArguments
    //       把所有 JSON 值都转成文本，而 MCP 没有 ToolBinder 那一层兜底。
    //       全部用合成 Schema 断言，不连服务器、不依赖网络。
    // -----------------------------------------------------------------
    static void TestMcpArgCoercion268()
    {
        Console.WriteLine("【测试 3.268】MCP 参数按 inputSchema 还原类型");

        static System.Text.Json.JsonElement Schema(string json)
            => System.Text.Json.JsonDocument.Parse(json).RootElement.Clone();

        static SKAgent.Llm.ToolArguments Args(params (string Key, object? Value)[] items)
        {
            var a = new SKAgent.Llm.ToolArguments();
            foreach (var (k, v) in items) a[k] = v;
            return a;
        }

        var peSchema = Schema("""
            {"type":"object","properties":{
              "path":{"type":"string"},
              "max_dlls":{"type":"integer"},
              "max_file_bytes":{"type":"integer"},
              "ratio":{"type":"number"},
              "verbose":{"type":"boolean"}
            },"required":["path"]}
            """);

        // ① 真实形态：三个整数字段都是字符串 → 全部还原成 long；path 保持字符串
        var raw = Args(("path", @"C:\x\a.exe"), ("max_dlls", "200"),
            ("max_file_bytes", "134217728"), ("verbose", "True"));
        var coerced = McpPlugin.CoerceArgumentsToSchema(raw, peSchema)!;
        var okInts = coerced["max_dlls"] is long d1 && d1 == 200
            && coerced["max_file_bytes"] is long d2 && d2 == 134217728L
            && coerced["verbose"] is bool b1 && b1
            && coerced["path"] is string p1 && p1 == @"C:\x\a.exe";

        // ② 不改调用方传进来的字典（并行批次会共享参数对象）
        var okNoMutation = raw["max_dlls"] is string;

        // ③ 看起来像数字的 **string** 字段不动——「00123」是编号不是数
        var codeSchema = Schema("""{"type":"object","properties":{"code":{"type":"string"}}}""");
        var codeArgs = Args(("code", "00123"));
        var okStringKept = ReferenceEquals(McpPlugin.CoerceArgumentsToSchema(codeArgs, codeSchema), codeArgs)
            && codeArgs["code"] is string;

        // ④ 转不动就原样放行（让服务器按它自己的规则拒绝），不要在客户端造一个陌生的值
        var garbage = Args(("max_dlls", "lots"));
        var garbageOut = McpPlugin.CoerceArgumentsToSchema(garbage, peSchema)!;
        var okGarbage = garbageOut["max_dlls"] is string g && g == "lots";

        // ⑤ 已经是 JSON 类型的值（测试构造 / 直接调用）不重复处理
        var typedIn = Args(("max_dlls", 7L));
        var okTypedPassThrough = ReferenceEquals(McpPlugin.CoerceArgumentsToSchema(typedIn, peSchema), typedIn);

        // ⑥ 联合类型 ["integer","null"] 与 anyOf 分支同样能还原
        var unionSchema = Schema("""
            {"type":"object","properties":{
              "limit":{"type":["integer","null"]},
              "either":{"anyOf":[{"type":"integer"},{"type":"string"}]}
            }}
            """);
        var unionOut = McpPlugin.CoerceArgumentsToSchema(Args(("limit", "5"), ("either", "9")), unionSchema)!;
        var okUnion = unionOut["limit"] is long l1 && l1 == 5 && unionOut["either"] is long l2 && l2 == 9;

        // ⑦ array / object：JSON 文本还原成 JsonElement（必须是 Clone 出来的独立元素）
        var complexSchema = Schema("""
            {"type":"object","properties":{
              "paths":{"type":"array","items":{"type":"string"}},
              "opts":{"type":"object"}
            }}
            """);
        var complexOut = McpPlugin.CoerceArgumentsToSchema(
            Args(("paths", """["a.txt","b.txt"]"""), ("opts", """{"deep":true}""")), complexSchema)!;
        var okComplex = complexOut["paths"] is System.Text.Json.JsonElement arr
                        && arr.ValueKind == System.Text.Json.JsonValueKind.Array && arr.GetArrayLength() == 2
                        && complexOut["opts"] is System.Text.Json.JsonElement obj
                        && obj.ValueKind == System.Text.Json.JsonValueKind.Object
                        && obj.GetProperty("deep").GetBoolean();

        // ⑧ 声明是 array 但给的不是 JSON 数组 → 不转（别把 "a.txt" 包成 ["a.txt"]，服务器要自己报错）
        var badArray = McpPlugin.CoerceArgumentsToSchema(Args(("paths", "a.txt")), complexSchema)!;
        var okArrayMismatch = badArray["paths"] is string;

        // ⑨ null / 空字典 / 非 object Schema：原样返回，不抛
        var okEdges = McpPlugin.CoerceArgumentsToSchema(null, peSchema) is null
            && McpPlugin.CoerceArgumentsToSchema(Args(), peSchema) is { Count: 0 }
            && McpPlugin.CoerceArgumentsToSchema(Args(("max_dlls", "1")), default) is { } unchanged
            && unchanged["max_dlls"] is string;

        // ⑩ 大小写不一致的属性名也能对上（服务器 Schema 区分大小写，但模型偶有失误）
        var okCaseInsensitive = McpPlugin.CoerceArgumentsToSchema(Args(("Max_Dlls", "3")), peSchema)!["Max_Dlls"] is long c3
                                && c3 == 3;

        Console.WriteLine($"  整数字段字符串还原: {(okInts ? "OK" : "FAIL")}");
        Console.WriteLine($"  不修改入参字典: {(okNoMutation ? "OK" : "FAIL")}");
        Console.WriteLine($"  string 字段不误转: {(okStringKept ? "OK" : "FAIL")}");
        Console.WriteLine($"  转不动原样放行: {(okGarbage ? "OK" : "FAIL")}");
        Console.WriteLine($"  已是最新类型不再处理: {(okTypedPassThrough ? "OK" : "FAIL")}");
        Console.WriteLine($"  联合类型/anyOf: {(okUnion ? "OK" : "FAIL")}");
        Console.WriteLine($"  array/object 还原为 JSON: {(okComplex ? "OK" : "FAIL")}");
        Console.WriteLine($"  类型不匹配不硬转: {(okArrayMismatch ? "OK" : "FAIL")}");
        Console.WriteLine($"  边界不炸: {(okEdges ? "OK" : "FAIL")}");
        Console.WriteLine($"  属性名大小写容错: {(okCaseInsensitive ? "OK" : "FAIL")}");

        var ok268 = okInts && okNoMutation && okStringKept && okGarbage && okTypedPassThrough
                    && okUnion && okComplex && okArrayMismatch && okEdges && okCaseInsensitive;
        Console.WriteLine($"  【测试 3.268】{(ok268 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.269 重复结果丢弃泛化到任意工具
    //       来历：同一会话里 inspect_pe_imports 同参数同结果连跑 19 次，每次 9995 字节
    //       （≈190KB 全是同一份 JSON）。旧实现只在第 2 次提醒一句，之后一路沉默。
    //       新判据与工具种类无关：**内容逐字节相同**且到第 5 次就丢正文；list_files 仍第 3 次。
    // -----------------------------------------------------------------
    static void TestRepeatDropGeneralized269()
    {
        Console.WriteLine("【测试 3.269】重复结果丢弃泛化（任意工具第 5 次起不回正文）");

        static SKAgent.Llm.FunctionCallContent Call269(string fn, params (string Key, object? Value)[] args)
        {
            var a = new SKAgent.Llm.ToolArguments();
            foreach (var (k, v) in args) a[k] = v;
            return new SKAgent.Llm.FunctionCallContent(fn, "rea", null, a);
        }

        // ① MCP 工具（原 list_files 之外的类型）：1-4 次保留正文，第 5 次起丢弃
        var guard = new ToolRepeatGuard();
        var pe = Call269("inspect_pe_imports", ("path", @"C:\x\a.exe"), ("max_dlls", "200"));
        var payload = new string('x', 9995);
        var v1 = guard.ObserveWithVerdict(pe, payload);
        var v2 = guard.ObserveWithVerdict(pe, payload);
        var v4 = guard.ObserveWithVerdict(pe, payload);
        guard.ObserveWithVerdict(pe, payload);            // 第 5 次
        var v5 = guard.ObserveWithVerdict(pe, payload);
        var okGeneralized = !v1.DropResult && v1.Text is null
            && !v2.DropResult && v2.Text!.Contains("完全相同", StringComparison.Ordinal)
            && !v4.DropResult
            && v5.DropResult && v5.Text!.Contains("不再重复返回正文", StringComparison.Ordinal)
            && !v5.Text.Contains("返回结果与上次", StringComparison.Ordinal)
            && v5.Text.Contains("inspect_pe_imports", StringComparison.Ordinal);

        // ② list_files 仍按更早的阈值（第 3 次）
        var listGuard = new ToolRepeatGuard();
        var ls = Call269("list_files", ("dir", "."));
        listGuard.ObserveWithVerdict(ls, "- a\n- b");
        listGuard.ObserveWithVerdict(ls, "- a\n- b");
        var ls3 = listGuard.ObserveWithVerdict(ls, "- a\n- b");
        var okListStill3 = ls3.DropResult;

        // ③ 内容只要有变化就不丢（读→写→再读是合法操作）
        var changing = new ToolRepeatGuard();
        var read = Call269("read_file", ("path", "a.txt"));
        var drops = Enumerable.Range(1, 12)
            .Select(i => changing.ObserveWithVerdict(read, $"v{i}"))
            .Count(x => x.DropResult);
        var okChangingNeverDrops = drops == 0;

        // ④ 丢弃时给的下一步按工具类别不同（不能被当成所有工具都一样）
        var mcpAdvice = v5.Text!;
        var readGuard = new ToolRepeatGuard();
        var rf = Call269("read_file", ("path", "a.txt"));
        var rfVerdicts = Enumerable.Range(0, 5).Select(_ => readGuard.ObserveWithVerdict(rf, "same")).ToList();
        var okAdvicePerTool = mcpAdvice.Contains("换参数、换工具或换思路", StringComparison.Ordinal)
            && rfVerdicts[^1].DropResult
            && rfVerdicts[^1].Text!.Contains("offset/limit", StringComparison.Ordinal);

        // ⑤ todo_write 依旧透明（整表覆盖型工具）
        var todoGuard = new ToolRepeatGuard();
        var todo = Call269("todo_write", ("todos", "[]"));
        var okTodoTransparent = Enumerable.Range(0, 10)
            .All(_ => { var v = todoGuard.ObserveWithVerdict(todo, "清单已更新"); return !v.DropResult && v.Text is null; });

        Console.WriteLine($"  第 5 次起丢弃任意工具正文: {(okGeneralized ? "OK" : "FAIL")}");
        Console.WriteLine($"  list_files 仍第 3 次: {(okListStill3 ? "OK" : "FAIL")}");
        Console.WriteLine($"  内容变化永不丢弃: {(okChangingNeverDrops ? "OK" : "FAIL")}");
        Console.WriteLine($"  丢弃时按工具给下一步: {(okAdvicePerTool ? "OK" : "FAIL")}");
        Console.WriteLine($"  todo_write 透明: {(okTodoTransparent ? "OK" : "FAIL")}");

        var ok269 = okGeneralized && okListStill3 && okChangingNeverDrops && okAdvicePerTool && okTodoTransparent;
        Console.WriteLine($"  【测试 3.269】{(ok269 ? "全部 OK" : "存在失败项")}\n");
        if (!okGeneralized) Console.WriteLine($"    实际文案: {v5.Text}");
        if (!okAdvicePerTool) Console.WriteLine($"    read_file 文案: {rfVerdicts[^1].Text}");
    }

    // -----------------------------------------------------------------
    // 3.270 内置 strings（二进制里的可打印串）
    //       来历：同一会话分析 28MB PE 时，read_file 拒绝二进制、grep 跳过二进制、
    //       file_outline 说不适用——模型只能去调外部 strings/rizin（都没装），
    //       最后手写 Python 脚本、跑完再删。而答案（「计量业务管理平台」「Wise Installation」）
    //       就在 0x3a61 起的 GBK 串里，一个确定性提取就能拿到。
    //       全部用合成字节断言，不依赖样本文件。
    // -----------------------------------------------------------------
    static void TestStringsTool270()
    {
        Console.WriteLine("【测试 3.270】内置 strings：二进制里按编码与词形提取可打印串");

        // 构造一段仿 PE 的字节：ASCII 串 + NUL + GBK 中文 + UTF-8 中文 + 随机二进制噪声
        var gbk = System.Text.Encoding.GetEncoding("GBK");
        var gbkBytes = gbk.GetBytes("计量业务管理平台 安装");
        var utf8Bytes = System.Text.Encoding.UTF8.GetBytes("用户手册.pdf");
        var parts = new List<byte>();
        parts.AddRange("MZ"u8.ToArray());
        parts.Add(0);
        parts.AddRange("Wise Installation 向导 - setup stub"u8.ToArray());
        parts.Add(0);
        parts.AddRange(gbkBytes);
        parts.Add(0);
        parts.AddRange(utf8Bytes);
        parts.Add(0);
        // 随机噪声（含 0-255 全谱，模拟加密段）
        for (var i = 0; i < 512; i++) parts.Add((byte)(i * 37 + 11));
        parts.Add(0);
        parts.AddRange("KERNEL32.dll"u8.ToArray());
        parts.Add(0);
        var bytes = parts.ToArray();

        // ① auto：ASCII、GBK 中文、UTF-8 中文都能取到
        var all = FileSystemPlugin.ExtractStrings(bytes, "auto", minLength: 4, wordOnly: true, limit: 200,
            out var scanned);
        var texts = all.Select(x => x.Text).ToList();
        var gbkHit = all.FirstOrDefault(x => x.Text.Contains("计量业务管理平台", StringComparison.Ordinal));
        var okAuto = texts.Any(t => t.Contains("Wise Installation", StringComparison.Ordinal))
            && texts.Any(t => t.Contains("KERNEL32.dll", StringComparison.Ordinal))
            && gbkHit.Text is not null
            && gbkHit.Encoding == "gbk"
            && texts.Any(t => t.Contains("用户手册", StringComparison.Ordinal));

        // ② 偏移可回指原位置（拿 0x3a61 那类偏移回读字节，必须是同一段串的头）
        var okOffset = gbkHit.Text is not null
            && bytes[gbkHit.Offset] == gbkBytes[0]
            && gbkHit.Offset >= 0 && gbkHit.Offset < bytes.Length;

        // ③ wordOnly：关掉噪声，打开的能取到（词形判定不把正常串筛掉）
        var noisy = FileSystemPlugin.ExtractStrings(bytes, "auto", 4, wordOnly: false, 2000, out var noisyScanned);
        var okWordOnlyFilters = noisy.Count >= all.Count && scanned <= noisyScanned;

        // ④ 词形判据本身：正常串过、随机短符号混合不过
        var okWordLike = FileSystemPlugin.IsWordLikeString("Wise Installation")
            && FileSystemPlugin.IsWordLikeString(@"C:\Windows\System32\KERNEL32.dll")
            && FileSystemPlugin.IsWordLikeString("计量业务管理平台")
            && FileSystemPlugin.IsWordLikeString("用户手册.pdf")
            && !FileSystemPlugin.IsWordLikeString("Q#9$x")
            && !FileSystemPlugin.IsWordLikeString("Zz7!");

        // ⑤ 纯噪声窗口：一条词形串都没有，且结果**如实说明**（不能静默返回空）
        var noise = new byte[512];
        for (var i = 0; i < noise.Length; i++) noise[i] = (byte)(i * 97 + 3);
        var noiseOut = FileSystemPlugin.ExtractStrings(noise, "auto", 8, wordOnly: true, 50, out _);
        var okNoiseEmpty = noiseOut.Count == 0;

        // ⑥ UTF-16LE：ASCII 与中文都能解出
        var utf16 = new List<byte>();
        foreach (var ch in "UpdateScreen") { utf16.Add((byte)ch); utf16.Add(0); }
        utf16.Add(0); utf16.Add(0);
        var utf16Out = FileSystemPlugin.ExtractStrings([.. utf16], "utf16le", 4, true, 50, out _);
        var okUtf16 = utf16Out.Count == 1 && utf16Out[0].Text == "UpdateScreen";

        // ⑦ 纯 ASCII 模式不把 GBK 当汉字解（避免乱码伪装成中文）
        var asciiOnly = FileSystemPlugin.ExtractStrings(bytes, "ascii", 4, wordOnly: true, 200, out _);
        var okAsciiOnly = !asciiOnly.Any(x => x.Text.Contains("计量", StringComparison.Ordinal));

        // ⑧ minLength 生效
        var longOnly = FileSystemPlugin.ExtractStrings(bytes, "auto", 20, wordOnly: true, 200, out _);
        var okMinLength = longOnly.All(x => x.Text.Length >= 20);

        // ⑨ 空字节数组不炸
        var okEmpty = FileSystemPlugin.ExtractStrings([], "auto", 4, true, 10, out var emptyScanned).Count == 0
                      && emptyScanned == 0;

        // ⑩ 偏移解析：0x 前缀 / 十进制 / 非法回退
        var okParse = FileSystemPlugin.ParseByteCount("0x3a00", -1) == 0x3a00
            && FileSystemPlugin.ParseByteCount("14848", -1) == 14848
            && FileSystemPlugin.ParseByteCount(null, 7) == 7
            && FileSystemPlugin.ParseByteCount("xyz", 9) == 9;

        // ⑪ read_file 不再静默返回乱码：解码后的文本成片控制字符就如实拒绝并指路 strings。
        //    口径是**占比**（≥10%）不是「出现一个 NUL」——会话 20261128-091837 里模型自己写的
        //    .agent-tmp/cn_strings.txt 首 8000 字符含 153 个 U+0000（1.9%），是正常 UTF-8 文本，
        //    按「有 NUL 就算二进制」判会让 read_file / grep 同时失效。详细回归见 3.320。
        var okBinaryText = FileSystemPlugin.LooksBinaryText(new string('\0', 900) + new string('字', 100))
            && FileSystemPlugin.LooksBinaryText("abc\0def")   // 短样本按旧口径：有控制字符即二进制
            && !FileSystemPlugin.LooksBinaryText("正常文本\n没有 NUL")
            && !FileSystemPlugin.LooksBinaryText("");

        // ⑫ 真文件走完整路径（打开/窗口/渲染都在里面）：拿测试自身编译出的 DLL，
        //    托管 PE 里一定有 ASCII 明文，且结果行必须是「0x偏移 [编码] 文本」
        var selfDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var selfPlugin = new FileSystemPlugin(selfDir);
        var selfDll = Path.GetFileName(typeof(Program).Assembly.Location);
        var selfOut = selfPlugin.Strings(selfDll, offset: null, length: null, encoding: "auto",
            minLength: 6, maxResults: 3000, wordOnly: true);
        var okRealFile = selfOut.Contains("文件: ", StringComparison.Ordinal)
            && selfOut.Contains("E2ETest.dll", StringComparison.Ordinal)
            && System.Text.RegularExpressions.Regex.IsMatch(selfOut, @"0x[0-9A-F]+  \[(ascii|utf8|gbk|utf16)\]  \S")
            && !selfOut.Contains("二进制文件", StringComparison.Ordinal);

        // ⑬ offset 越界如实说明，而不是空结果糊过去
        var tailOut = selfPlugin.Strings(selfDll, offset: "99999999999", length: null);
        var okOutOfRange = tailOut.Contains("已到文件末尾", StringComparison.Ordinal);

        // ⑭ 编码歧义不被「合法 GB2312 对」带偏：GBK 中文串里的字节不能按 UTF-8 解成西里尔字母，
        //    反过来西文重音字母（é = C3 A9，也是合法 GB2312 对）也不能被当成汉字
        var gbkText = FileSystemPlugin.ExtractStrings(gbkBytes, "auto", 2, true, 10, out _);
        var accent = System.Text.Encoding.UTF8.GetBytes("café crème");
        var accentOut = FileSystemPlugin.ExtractStrings(accent, "auto", 4, true, 10, out _);
        var okNoCyrillic = gbkText.Count == 1
                           && gbkText[0].Text.StartsWith("计量业务管理平台", StringComparison.Ordinal)
                           && gbkText[0].Encoding == "gbk"
                           && accentOut.Count == 1 && accentOut[0].Text == "café crème"
                           && accentOut[0].Encoding == "utf8";

        Console.WriteLine($"  auto 混扫 ASCII/GBK/UTF-8: {(okAuto ? "OK" : "FAIL")}");
        Console.WriteLine($"  偏移回指原字节: {(okOffset ? "OK" : "FAIL")}");
        Console.WriteLine($"  wordOnly 过滤噪声: {(okWordOnlyFilters ? "OK" : "FAIL")}");
        Console.WriteLine($"  词形判据: {(okWordLike ? "OK" : "FAIL")}");
        Console.WriteLine($"  纯噪声无词形串: {(okNoiseEmpty ? "OK" : "FAIL")}");
        Console.WriteLine($"  UTF-16LE: {(okUtf16 ? "OK" : "FAIL")}");
        Console.WriteLine($"  ascii 模式不解 GBK: {(okAsciiOnly ? "OK" : "FAIL")}");
        Console.WriteLine($"  minLength 生效: {(okMinLength ? "OK" : "FAIL")}");
        Console.WriteLine($"  空输入不炸: {(okEmpty ? "OK" : "FAIL")}");
        Console.WriteLine($"  偏移解析: {(okParse ? "OK" : "FAIL")}");
        Console.WriteLine($"  read_file 识破二进制: {(okBinaryText ? "OK" : "FAIL")}");
        Console.WriteLine($"  真实文件端到端: {(okRealFile ? "OK" : "FAIL")}");
        Console.WriteLine($"  offset 越界如实说明: {(okOutOfRange ? "OK" : "FAIL")}");
        Console.WriteLine($"  GBK/UTF-8 歧义不串味: {(okNoCyrillic ? "OK" : "FAIL")}");

        var ok270 = okAuto && okOffset && okWordOnlyFilters && okWordLike && okNoiseEmpty && okUtf16
                    && okAsciiOnly && okMinLength && okEmpty && okParse && okBinaryText
                    && okRealFile && okOutOfRange && okNoCyrillic;
        Console.WriteLine($"  【测试 3.270】{(ok270 ? "全部 OK" : "存在失败项")}\n");
        if (!okAuto)
            Console.WriteLine($"    实际串({all.Count}/{scanned}): "
                + string.Join(" | ", all.Take(10).Select(x => $"[{x.Encoding}@{x.Offset}]{x.Text}")));
        if (!okRealFile)
            Console.WriteLine($"    真文件输出: {selfDll} -> {(selfOut.Length > 400 ? selfOut[..400] : selfOut)}");
        if (!okOutOfRange)
            Console.WriteLine($"    越界输出: {(tailOut.Length > 200 ? tailOut[..200] : tailOut)}");
        if (!okNoCyrillic)
            Console.WriteLine($"    gbk='{string.Join("|", gbkText.Select(x => x.Text + "/" + x.Encoding))}' "
                + $"accent='{string.Join("|", accentOut.Select(x => x.Text + "/" + x.Encoding))}'");
    }

    // -----------------------------------------------------------------
    // 3.271 执行者闭集声明：弹不弹框只看 show_intent 的 executor，不再猜关键词
    //       来历（会话 20261116-230022）：用户让模型「使用 rea-agents 逆向根目录的 exe 文件」，
    //       纯二进制分析、根本不涉及业务逻辑。模型在 rules 里如实写了「纯分析任务…
    //       不涉及业务状态与定时执行者。」——它在**声明不做**这件事，系统却弹出
    //       「计划里要新建执行者（定时任务 / 后台服务），请确认：」。
    //       用户原话：「可笑的是 询问的时候有含创建定时任务」。
    //       老做法：对 rules / plan 做关键词推断决定是否阻塞。两边都不可靠——放宽误报（本次事故），
    //       收紧漏报。现在改成模型用一个**必填闭集** executor 自己声明，程序只做枚举相等比较：
    //       **只有 NewBackground 阻塞**，其余一律放行；正文与声明矛盾时只给软提醒，不阻塞。
    //       本用例钉住：① 声明优先于关键词；② 唯一阻塞判据；③ 软提醒不越界成阻塞；
    //       ④ 关键词推断仍服务软提醒与请求前 nudge（本次会话原文软提醒也不该响）。
    // -----------------------------------------------------------------
    static void TestScopeNegation271()
    {
        Console.WriteLine("【测试 3.271】执行者闭集声明（弹框只看 executor，不再猜关键词）");

        // ① 本次会话的真实原文 + 模型声明 None → 不阻塞。关键词引擎怎么看都不重要。
        var realRules271 = "纯分析任务：不改动被测 EXE、不运行它，只读文件；临时脚本与产物放 .agent-tmp，"
            + "最终报告写入项目根目录。不涉及业务状态与定时执行者。";
        var okReal271 = !IntentionPlugin.NeedsExecutorPrompt(IntentionPlugin.ExecutorKind.None)
                        && IntentionPlugin.ExecutorMismatchNote(IntentionPlugin.ExecutorKind.None, realRules271, null) is null
                        && !TimeDrivenNudge.LooksTimeDriven(realRules271);

        // ② 声明优先于关键词：正文里明明写着「新建定时任务」（旧逻辑会阻塞），
        //    只要声明不是 NewBackground 就不阻塞——只落到软提醒。这是本次改动的核心：
        //    把「读不读得懂排除句 / 像不像要新建执行者」从程序转移给已经读懂需求的模型。
        var executorKinds271 = new[]
        {
            IntentionPlugin.ExecutorKind.None,
            IntentionPlugin.ExecutorKind.QueryTime,
            IntentionPlugin.ExecutorKind.UserAction,
            IntentionPlugin.ExecutorKind.External,
        };
        // 旧逻辑对这两段正文一定返回 true（关键词引擎现在仍然这么判，见 ⑥），
        // 所以下面断言的是「声明把阻塞闸门关掉了」，而不是「引擎看不出关键词」。
        var keywordSaysYes271 = TimeDrivenNudge.NeedsExecutorConfirmation("新建定时任务每天扫描")
                                && TimeDrivenNudge.NeedsExecutorConfirmation("1) 加 HostedService");
        var blockingKinds271 = executorKinds271
            .Where(k => IntentionPlugin.NeedsExecutorPrompt(k))
            .ToList();

        // ③ 唯一阻塞判据：NewBackground。其余四个都不阻塞。
        var okOnly271 = IntentionPlugin.NeedsExecutorPrompt(IntentionPlugin.ExecutorKind.NewBackground)
                        && executorKinds271.All(k => !IntentionPlugin.NeedsExecutorPrompt(k));

        // ④ 软提醒：声明 None 但正文仍是「要新建定时任务」的写法 → 提醒；正文与声明一致 → 不提醒。
        //    提醒只写进回执，绝不改变是否继续执行（否则又变回阻塞，等于把老毛病挪个地方）。
        var okMismatch271 =
            IntentionPlugin.ExecutorMismatchNote(IntentionPlugin.ExecutorKind.None, "新建定时任务每天扫描", null) is { } note271
            && note271.Contains("NewBackground", StringComparison.Ordinal)
            && IntentionPlugin.ExecutorMismatchNote(IntentionPlugin.ExecutorKind.None, realRules271, null) is null
            && IntentionPlugin.ExecutorMismatchNote(IntentionPlugin.ExecutorKind.NewBackground, "新建定时任务每天扫描", null) is null
            && IntentionPlugin.ExecutorMismatchNote(IntentionPlugin.ExecutorKind.External, "定时任务在其他项目中", null) is null;

        // ⑤ 范围否定仍服务软提醒：整类排除句式不该被当成「像要新建执行者」而误提醒；
        //    否定不能越界（「不涉及业务状态，但需要新建定时任务」照常提醒）。
        string[] scopeNegated271 =
        [
            "不涉及业务状态与定时执行者",
            "不涉及任何定时任务",
            "不含后台服务与定时任务",
            "不包含、也不涉及定时任务",
            "本任务与调度无关，不涉及定时任务",
            "纯分析任务，不相关于任何后台服务",
            "不牵涉业务状态、定时任务、后台服务",
        ];
        var falseAlarm271 = scopeNegated271
            .Where(t => IntentionPlugin.ExecutorMismatchNote(IntentionPlugin.ExecutorKind.None, t, null) is not null)
            .ToList();
        string[] mustNote271 =
        [
            "不涉及业务状态，但需要新建定时任务每天扫描",
            "不涉及前端，后端加定时任务",
            "不包含报表模块；另外新增后台服务轮询",
            "不需要复杂的判定，直接加 HostedService",
            "不涉及业务状态与定时执行者\n4) 新建定时任务处理超期订单",
            "不含任何后台服务。定时任务每天凌晨跑",
        ];
        var missedNote271 = mustNote271
            .Where(t => IntentionPlugin.ExecutorMismatchNote(IntentionPlugin.ExecutorKind.None, t, null) is null)
            .ToList();
        var okScope271 = falseAlarm271.Count == 0 && missedNote271.Count == 0;

        // ⑥ 关键词推断没有退化：请求前 nudge 与软提醒仍靠它，范围否定照常生效；
        //    用户消息里的时间词照常触发。
        var okGuard271 = TimeDrivenNudge.LooksTimeDriven("超过30天没有跟进就掉公海")
            && TimeDrivenNudge.LooksTimeDriven("每天凌晨自动清理过期数据")
            && !TimeDrivenNudge.LooksTimeDriven("不涉及业务状态与定时执行者")
            && TimeDrivenNudge.LooksTimeDriven("一个月没有跟进就自动掉公海")
            && !TimeDrivenNudge.LooksTimeDriven("使用 rea-agents 逆向根目录的 exe 文件")
            && TimeDrivenNudge.NeedsExecutorConfirmation("新建定时任务每天扫描")
            && !TimeDrivenNudge.NeedsExecutorConfirmation("仅查询时计算、不落库");

        // ⑦ 枚举参数真的能从线上文本绑定进来。executor 是本项目**第一个**枚举类型的工具参数，
        //    上线前实测发现 ToolBinder 的 TypeCode switch 抢在枚举分支前面：枚举的 TypeCode 就是底层
        //    Int32，落在 `case TypeCode.Int32 …: return false` 上，于是 "None" 被判成非法取值——
        //    工具永远调不通。这里按线上路径（字符串 → 枚举）逐个取值钉一遍。
        var boundKinds271 = Enum.GetNames<IntentionPlugin.ExecutorKind>()
            .Select(n =>
            {
                try { return (IntentionPlugin.ExecutorKind?)ToolBinder.ConvertValue(n, typeof(IntentionPlugin.ExecutorKind), "executor", AgentService.ToolJsonOptions)!; }
                catch (Exception) { return null; }
            })
            .ToList();
        var okBind271 = boundKinds271.Count == 5
            && boundKinds271.All(k => k is not null)
            && boundKinds271.Select(k => k!.Value).SequenceEqual(
                new[]
                {
                    IntentionPlugin.ExecutorKind.None, IntentionPlugin.ExecutorKind.QueryTime,
                    IntentionPlugin.ExecutorKind.UserAction, IntentionPlugin.ExecutorKind.External,
                    IntentionPlugin.ExecutorKind.NewBackground,
                })
            // 大小写不敏感（Enum.TryParse 口径）
            && (IntentionPlugin.ExecutorKind?)ToolBinder.ConvertValue("newbackground", typeof(IntentionPlugin.ExecutorKind), "executor", AgentService.ToolJsonOptions)
               == IntentionPlugin.ExecutorKind.NewBackground
            // 非法值必须报错，不能静默落到默认枚举成员：None 就是「不阻塞」，猜错等于闸门失效
            && Throws271("Nope") && Throws271("") && Throws271("4");

        static bool Throws271(string text)
        {
            try { ToolBinder.ConvertValue(text, typeof(IntentionPlugin.ExecutorKind), "executor", AgentService.ToolJsonOptions); return false; }
            catch (Exception) { return true; }
        }

        Console.WriteLine($"  本次会话声明 None 不弹框: {(okReal271 ? "OK" : "FAIL")}");
        Console.WriteLine($"  枚举参数可绑定（非法值报错）: {(okBind271 ? "OK" : "FAIL")}");
        Console.WriteLine($"  声明优先于关键词: {(keywordSaysYes271 && blockingKinds271.Count == 0 ? "OK" : "FAIL")}");
        Console.WriteLine($"  唯一阻塞判据 NewBackground: {(okOnly271 ? "OK" : "FAIL")}");
        Console.WriteLine($"  矛盾只软提醒: {(okMismatch271 ? "OK" : "FAIL")}");
        Console.WriteLine($"  范围否定仍服务软提醒: {(okScope271 ? "OK" : "FAIL")}");
        Console.WriteLine($"  关键词推断未退化: {(okGuard271 ? "OK" : "FAIL")}");

        var ok271 = okReal271 && keywordSaysYes271 && blockingKinds271.Count == 0 && okOnly271
                    && okMismatch271 && okScope271 && okGuard271 && okBind271;
        Console.WriteLine($"  【测试 3.271】{(ok271 ? "全部 OK" : "存在失败项")}\n");
        if (falseAlarm271.Count > 0) Console.WriteLine($"    软提醒误报: {string.Join(" / ", falseAlarm271)}");
        if (missedNote271.Count > 0) Console.WriteLine($"    软提醒漏报: {string.Join(" / ", missedNote271)}");
    }

    // -----------------------------------------------------------------
    // 3.272 轮末推荐下一步：宁可不说，也不说废话
    //       来自会话 20261117-100908——本轮结尾 .NET 与前端构建全绿、6 项清单全部完成、
    //       8 个交付物已声明，输入框却预填「先解决刚才 run_command 的失败，再继续推进任务」。
    //       那条失败是早先一次 `grep`（本机没有）和一次已确认无关的 typecheck，模型之后换了方法
    //       并且把两种构建都跑绿了。判据必须看**顺序**，不是「哪个工具最后一次没成功」。
    // -----------------------------------------------------------------
    static void TestSuggestion272()
    {
        Console.WriteLine("【测试 3.272】轮末推荐下一步：没有值得推荐的事就不预填");

        // ① 复现本次会话的工具轨迹（顺序即事实）：
        //    构建红 → 修 → 构建绿 → 改文件 → 构建绿 → grep 不存在(失败) → typecheck(失败) →
        //    读日志 → 前端构建绿 → .NET 构建绿。收尾时账上仍有两条 run_command 失败，
        //    但都在最后一次成功验证之前发生，且模型早已换了方法。
        var ledger272 = new TurnToolLedger();
        ledger272.Record("run_build", failed: true, verification: true, verified: false, wrote: false);
        ledger272.Record("edit_file", failed: false, verification: false, verified: false, wrote: true);
        ledger272.Record("run_build", failed: false, verification: true, verified: true, wrote: false);
        ledger272.Record("edit_file", failed: false, verification: false, verified: false, wrote: true);
        ledger272.Record("run_build", failed: false, verification: true, verified: true, wrote: false);
        ledger272.Record("run_command", failed: true, verification: false, verified: false, wrote: false);
        ledger272.Record("run_command", failed: true, verification: false, verified: false, wrote: false);
        ledger272.Record("read_file", failed: false, verification: false, verified: false, wrote: false);
        ledger272.Record("run_build", failed: false, verification: true, verified: true, wrote: false);
        ledger272.Record("run_build", failed: false, verification: true, verified: true, wrote: false);

        var real272 = PromptSuggestion.Build(new PromptSuggestionContext
        {
            HadToolCalls = true,
            VerificationFailed = ledger272.VerificationFailed,
            FailedVerificationTool = ledger272.LastFailedVerificationTool,
            LastCallFailed = ledger272.LastCallFailed,
            LastFailedTool = ledger272.LastFailedTool,
            Verified = ledger272.HasVerified,
            ChangedAfterVerify = ledger272.ChangedAfterVerify,
        });
        var okReal272 = !ledger272.VerificationFailed
            && ledger272.UnresolvedFailures.Count == 0
            && real272 is null;
        Console.WriteLine($"  本次会话（构建全绿/清单做完）不推荐: {(okReal272 ? "OK" : "FAIL")}");

        // ② 同一工具先失败、后来换成功：最新结果覆盖，不会继续点名
        var retry272 = new TurnToolLedger();
        retry272.Record("run_command", failed: true, verification: false, verified: false, wrote: false);
        retry272.Record("run_command", failed: false, verification: false, verified: false, wrote: false);
        var okRetry272 = retry272.UnresolvedFailures.Count == 0;

        // ③ 失败之后一直没验证、且这失败就是最后一步 → 确实卡着，应当推荐换方法
        var stuck272 = new TurnToolLedger();
        stuck272.Record("run_build", failed: false, verification: true, verified: true, wrote: false);
        stuck272.Record("edit_file", failed: false, verification: false, verified: false, wrote: true);
        stuck272.Record("run_command", failed: true, verification: false, verified: false, wrote: false);
        var stuckSuggestion272 = PromptSuggestion.Build(new PromptSuggestionContext
        {
            HadToolCalls = true,
            VerificationFailed = stuck272.VerificationFailed,
            LastCallFailed = stuck272.LastCallFailed,
            LastFailedTool = stuck272.LastFailedTool,
            Verified = stuck272.HasVerified,
            ChangedAfterVerify = stuck272.ChangedAfterVerify,
            ChangedFiles = ["A.cs"],
        });
        //    「先绿后红」是旧判据的漏网之鱼：早先的写法是「本轮压根没验证过才算卡住」，
        //    于是先构建通过、最后一条命令失败会被误判成没事。判据应当是**先后**，不是「有没有绿过」。
        var okStuck272 = stuck272.UnresolvedFailures.Count == 1
            && stuck272.LastCallFailed
            && stuck272.LastFailedTool == "run_command"
            && stuckSuggestion272 is not null
            && stuckSuggestion272.Contains("run_command", StringComparison.Ordinal);

        // ④ 验证类失败不会被「另一次验证通过」覆盖：构建红、测试绿，仍然要先修构建
        var vfail272 = new TurnToolLedger();
        vfail272.Record("run_build", failed: true, verification: true, verified: false, wrote: false);
        vfail272.Record("run_tests", failed: false, verification: true, verified: true, wrote: false);
        var vfailSuggestion272 = PromptSuggestion.Build(new PromptSuggestionContext
        {
            HadToolCalls = true,
            VerificationFailed = vfail272.VerificationFailed,
            FailedVerificationTool = vfail272.LastFailedVerificationTool,
            Verified = vfail272.HasVerified,
        });
        var okVfail272 = vfail272.VerificationFailed
            && vfailSuggestion272 is not null
            && vfailSuggestion272.Contains("构建", StringComparison.Ordinal);
        Console.WriteLine($"  同工具重试/仍卡着/验证红优先: {(okRetry272 && okStuck272 && okVfail272 ? "OK" : "FAIL")}");

        // ⑤ 清单还有未完成项 → 点名下一项（优先 in_progress）；这比「再跑一次构建」更具体
        var todoSuggestion272 = PromptSuggestion.Build(new PromptSuggestionContext
        {
            HadToolCalls = true, Verified = true, UnfinishedTodos = 2,
            NextTodo = "前端：Index.vue 改为选项卡容器（我的客户/客户公海）",
        });
        var okTodo272 = todoSuggestion272 is not null
            && todoSuggestion272.Contains("2", StringComparison.Ordinal)
            && todoSuggestion272.Contains("Index.vue", StringComparison.Ordinal)
            && !todoSuggestion272.Contains('\n');

        // ⑥ 验证之后又改了文件 → 那次验证过期，应当提示重新验证
        var stale272 = new TurnToolLedger();
        stale272.Record("run_build", failed: false, verification: true, verified: true, wrote: false);
        stale272.Record("edit_file", failed: false, verification: false, verified: false, wrote: true);
        var staleSuggestion272 = PromptSuggestion.Build(new PromptSuggestionContext
        {
            HadToolCalls = true, Verified = stale272.HasVerified,
            ChangedAfterVerify = stale272.ChangedAfterVerify, ChangedFiles = ["Index.vue"],
        });
        var okStale272 = stale272.ChangedAfterVerify
            && staleSuggestion272 is not null
            && staleSuggestion272.Contains("Index.vue", StringComparison.Ordinal);

        // ⑦ 命令形态的构建也算验证（npm run build:prod 走 run_command）：失败同样进入账本
        var cmd272 = new TurnToolLedger();
        cmd272.Record("run_command", failed: false, verification: true, verified: true, wrote: false);
        var okCmd272 = cmd272.HasVerified && !cmd272.ChangedAfterVerify;

        // ⑧ 模型最后一句在反问用户 → 它在等人拍板，不再预填任何东西（哪怕是清单还剩几项）
        var ask272 = PromptSuggestion.Build(new PromptSuggestionContext
        {
            HadToolCalls = true, UnfinishedTodos = 3, NextTodo = "x", ReplyAsksUser = true,
        });
        var okAsk272 = ask272 is null
            && StatusQueryNudge.EndsWithQuestion("先做后端还是先做前端？")
            && StatusQueryNudge.EndsWithQuestion("先做后端还是先做前端?")
            && !StatusQueryNudge.EndsWithQuestion("已完成。\n\n以上。");
        // ⑨ 同类缺陷的另一处消费点：/goal 自动续行原本只问「这一轮调过工具没有」，于是一轮里
        //    每个调用都被拒/都报错也算「有进展」，连续卡住时永远触发不了 no-progress 阻塞。
        //    现在同读账本：调过工具 **且** 至少一个调用没失败才算进展。
        var noProgress272 = new TurnToolLedger();
        noProgress272.Record("run_command", failed: true, verification: false, verified: false, wrote: false);
        noProgress272.Record("edit_file", failed: true, verification: false, verified: false, wrote: true);
        var okNoProgress272 = !noProgress272.AnySucceeded;
        noProgress272.Record("edit_file", failed: false, verification: false, verified: false, wrote: true);
        var okProgress272 = noProgress272.AnySucceeded;
        Console.WriteLine($"  清单下一项/验证过期/命令形态验证: {(okTodo272 && okStale272 && okCmd272 ? "OK" : "FAIL")}");
        Console.WriteLine($"  反问用户时不推荐: {(okAsk272 ? "OK" : "FAIL")}");
        Console.WriteLine($"  全失败一轮不算目标进展: {(okNoProgress272 && okProgress272 ? "OK" : "FAIL")}");

        var ok272 = okReal272 && okRetry272 && okStuck272 && okVfail272 && okTodo272 && okStale272
                    && okCmd272 && okAsk272 && okNoProgress272 && okProgress272;
        Console.WriteLine($"  【测试 3.272】{(ok272 ? "全部 OK" : "存在失败项")}\n");
        if (!okReal272 && real272 is not null) Console.WriteLine($"    本次会话仍给出推荐: {real272}");
    }

    // -----------------------------------------------------------------
    // 3.273 换思路提醒：不同调用接连失败 = 思路堵死，不是参数写错
    //       来自会话 20261117-140403——用户让「用 rea-agents 逆向根目录的 exe」，第 1 轮 33 次调用
    //       里 12 次失败，试了 8 种解包手段（rea analyze / rea extract-artifact / where 7z /
    //       微信自带 7z / npx 7z-bin / @aspect-build7z / py7zr / 手写 extract_wise.py），
    //       每次失败就换一个参数再来。但中间穿插着成功的 --help / pip install / py -3 --version，
    //       **最长连续失败只有 2**，ToolFailureGuard 的「连续失败 5 次」永远等不到；
    //       同一个签名也从未重复到 3 次，拦截同样等不到。最后模型放弃逆向直接给开发计划，
    //       直到用户把另一个项目（上次已经解过同一个文件）的路径指给它。
    //       缺的不是「再多试一次」的提醒，而是「该换一类手段」的提醒。
    // -----------------------------------------------------------------
    static void TestMindsetNudge273()
    {
        Console.WriteLine("【测试 3.273】换思路提醒：不同调用接连失败 → 点明该换思路而不是换参数");

        static SKAgent.Llm.FunctionCallContent Call273(string fn, params (string Key, object? Value)[] args)
        {
            var a = new ToolArguments();
            foreach (var (k, v) in args) a[k] = v;
            return new FunctionCallContent(fn, "P", null, a);
        }

        NudgeGate.Reset();
        try
        {
            // ① 复现本次会话的失败形态：每次都换参数/换工具，中间穿插成功调用。
            //    注意：连续失败计数在第 6 个失败处仍是 1（前面刚成功过），旧护栏全程沉默。
            var guard273 = new ToolFailureGuard();
            var calls = new (string Fn, string Arg)[]
            {
                ("run_command", "npx rea-agents@latest analyze x --format json"),      // 失败 1
                ("run_command", "npx rea-agents@latest analyze x --format json"),      // 失败 1（同签名第 1 次失败）
                ("run_command", "npx rea-agents@latest extract-artifact x"),          // 失败 2
                ("run_command", "where 7z & where unzip"),                            // 失败 3
                ("run_command", "npx -y 7z-bin@latest --help"),                        // 失败 4
                ("run_command", "npx -y @aspect-build/7z x --help"),                   // 失败 5
                ("run_command", "py -3 .agent-tmp/extract_wise.py x out"),             // 失败 6
            };
            // 每次失败之后都插一条成功调用——这正是让「连续失败」判据失效的原因，
            // 也是实测会话里真实发生的事（pip install / --help / py -3 --version 都是成功的）。
            // 于是连续失败计数始终是 1，第 3 条闸门全程沉默。
            var distinctHint273 = string.Empty;
            for (var i = 0; i < calls.Length; i++)
            {
                var hint = guard273.Record(Call273(calls[i].Fn, ("command", calls[i].Arg)), failed: true);
                if (hint is not null && hint.Contains("换的是思路", StringComparison.Ordinal))
                    distinctHint273 = hint;
                guard273.Record(Call273("read_file", ("path", $"f{i}.txt")), failed: false);
            }
            // 7 条里第 2 条与第 1 条同签名（不同签名共 6 个），故恰好在第 6 个不同失败时触发，
            // 且此时连续失败计数只有 1——旧的三条判据一个都不会响。
            var fired273 = distinctHint273.Length > 0;
            var okDistinct273 = fired273
                && distinctHint273.Contains("不同的调用", StringComparison.Ordinal)
                && distinctHint273.Contains("这不是参数写错了", StringComparison.Ordinal)
                && distinctHint273.Contains("web_fetch", StringComparison.Ordinal)      // ①查资料
                && distinctHint273.Contains("SHA256", StringComparison.Ordinal)          // ②本机现成成果
                && distinctHint273.Contains("换一类完全不同的手段", StringComparison.Ordinal); // ③换工具族
            Console.WriteLine($"  不同调用接连失败 → 提示换思路: {(okDistinct273 ? "OK" : "FAIL")}");

            // ② 同一个调用重复失败不算「换思路」——那是死循环，归同签名护栏管
            var dupGuard273 = new ToolFailureGuard();
            var sameHint273 = string.Empty;
            for (var i = 0; i < 8; i++)
            {
                var hint = dupGuard273.Record(Call273("run_command", ("command", "type x")), failed: true);
                if (hint is not null && hint.Contains("换的是思路", StringComparison.Ordinal))
                    sameHint273 = hint;
            }
            var okSame273 = sameHint273.Length == 0 && dupGuard273.DistinctFailures == 1;
            Console.WriteLine($"  同一调用反复失败不触发换思路: {(okSame273 ? "OK" : "FAIL")}");

            // ③ 构建/测试失败不计入——编译错误逐个变着花样报是正常的迭代信号
            var buildGuard273 = new ToolFailureGuard();
            var buildHint273 = string.Empty;
            for (var i = 0; i < 8; i++)
            {
                var hint = buildGuard273.Record(
                    Call273("run_build", ("target", $"proj{i}.csproj")), failed: true);
                if (hint is not null && hint.Contains("换的是思路", StringComparison.Ordinal))
                    buildHint273 = hint;
            }
            // 命令形态的构建（run_command 跑 npm run build）同样不计入
            for (var i = 0; i < 8; i++)
            {
                var hint = buildGuard273.Record(
                    Call273("run_command", ("command", $"npm run build:pkg{i}")), failed: true);
                if (hint is not null && hint.Contains("换的是思路", StringComparison.Ordinal))
                    buildHint273 = hint;
            }
            var okBuild273 = buildHint273.Length == 0 && buildGuard273.DistinctFailures == 0;
            Console.WriteLine($"  构建/测试失败不计入换思路: {(okBuild273 ? "OK" : "FAIL")}");

            // ④ 只提示一次（不刷屏），且开关关掉后不再注入、但计数照常推进
            var onceGuard273 = new ToolFailureGuard();
            var mindsetCount273 = 0;
            for (var i = 0; i < 20; i++)
            {
                var hint = onceGuard273.Record(Call273("grep", ("pattern", $"p{i}")), failed: true);
                if (hint is not null && hint.Contains("换的是思路", StringComparison.Ordinal))
                    mindsetCount273++;
            }
            var okOnce273 = mindsetCount273 == 1 && onceGuard273.DistinctFailures == 20;
            Console.WriteLine($"  只提示一次且计数继续: {(okOnce273 ? "OK" : "FAIL")}");

            // ⑤ 每轮重置：上一轮的失败不该让下一轮一开口就被判「思路堵死」
            onceGuard273.Reset();
            var tooEarly273 = onceGuard273.Record(Call273("grep", ("pattern", "fresh")), failed: true);
            var okReset273 = onceGuard273.DistinctFailures == 1
                && (tooEarly273 is null || !tooEarly273.Contains("换的是思路", StringComparison.Ordinal));
            Console.WriteLine($"  每轮重置: {(okReset273 ? "OK" : "FAIL")}");

            // ⑥ 提示里的已试工具名按工具去重，不让同一个工具刷满列表（直接测产品代码里的那个函数）
            var toolsLine273 = ToolFailureGuard.DescribeTriedTools(
                ["run_command", "run_command", "strings", "run_command", "write_file"]);
            var okTools273 = toolsLine273 == "run_command / strings / write_file";
            Console.WriteLine($"  已试工具按名去重: {(okTools273 ? "OK" : "FAIL")}");

            var ok273 = okDistinct273 && okSame273 && okBuild273 && okOnce273 && okReset273 && okTools273;
            Console.WriteLine($"  【测试 3.273】{(ok273 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            NudgeGate.Reset();
        }
    }

    // -----------------------------------------------------------------
    // 3.274 跨项目索引：本机别的项目做过什么，程序自己记账，模型看一眼就知道该不该复用
    //       来自 3.273 那次会话留下的问题：模型不知道**本机**有现成成果。状态目录按项目物理隔离，
    //       会话头里也不记工作目录，于是另一个工作目录早就解过同一个文件（SHA256 相同）这件事
    //       它完全看不见，只能从零试 8 种手段。用户给的解法是「在 ~/.skagent 根目录记一份
    //       各项目的知识库/参与目录」——本用例验证那张**坐标卡**的合并、去重、上界、渲染与落盘。
    //       关键约束：只记坐标不记正文（隔离不破）；分开写一项目一文件（并发不互相覆盖）；
    //       任何坏文件都当缓存失效，绝不影响会话。
    // -----------------------------------------------------------------
    static void TestProjectIndex274()
    {
        Console.WriteLine("【测试 3.274】跨项目索引：只记坐标、分开存、可重建");

        var indexRoot274 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Index_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(indexRoot274);
        try
        {
            // ① 合并：知识分类以本次为准（删掉的分类型不该继续挂在索引里），
            //    涉及目录与产出做并集（上次做过的不会因为这次没碰就消失）
            var old274 = new ProjectIndex.ProjectRecord
            {
                Key = "proj-a-11111111",
                Path = @"E:\work\proj-a",
                Title = "解包 Wise 安装包",
                LastActive = new DateTime(2026, 11, 1, 10, 0, 0),
                KnowledgeTopics = ["逆向经验", "已删除的分类"],
                Directories = [@"E:\samples"],
                Artifacts =
                [
                    new ProjectIndex.ArtifactRecord
                    {
                        Sha256 = "AAAA1111BBBB2222", Name = "samples/wise.exe", Size = 28_000_000,
                        At = new DateTime(2026, 11, 1, 10, 0, 0),
                    },
                ],
            };
            var fresh274 = new ProjectIndex.ProjectRecord
            {
                Key = "proj-a-11111111",
                Path = @"E:\work\proj-a",
                Title = "又一次解包",
                LastActive = new DateTime(2026, 11, 18, 9, 0, 0),
                KnowledgeTopics = ["逆向经验", "7z 用法"],
                Directories = [@"E:\tools"],
                Artifacts =
                [
                    new ProjectIndex.ArtifactRecord
                    {
                        Sha256 = "AAAA1111BBBB2222", Name = "samples/wise.exe", Size = 28_000_000,
                        At = new DateTime(2026, 11, 18, 9, 0, 0),
                    },
                ],
            };
            var merged274 = ProjectIndex.Merge(old274, fresh274);
            var okMerge274 = merged274.KnowledgeTopics.SequenceEqual(["逆向经验", "7z 用法"])   // 已删除的分类消失
                             && merged274.Directories.SequenceEqual([@"E:\tools", @"E:\samples"]) // 并集且新的在前
                             && merged274.Artifacts.Count == 1                                   // 同 SHA256 去重
                             && merged274.Artifacts[0].At == new DateTime(2026, 11, 18, 9, 0, 0) // 新的覆盖旧的时间
                             && merged274.Title == "又一次解包"
                             && merged274.LastActive == new DateTime(2026, 11, 18, 9, 0, 0);
            Console.WriteLine($"  合并（分类以本次为准 / 目录并集 / 产出去重）: {(okMerge274 ? "OK" : "FAIL")}");

            // ② 上界：产出按新到旧截断到 MaxArtifactsPerProject，涉及目录同样有上界
            var many274 = new ProjectIndex.ProjectRecord
            {
                Key = "proj-b-22222222",
                LastActive = DateTime.Now,
                Artifacts = Enumerable.Range(0, ProjectIndex.MaxArtifactsPerProject + 20)
                    .Select(i => new ProjectIndex.ArtifactRecord
                    {
                        Sha256 = $"HASH{i:D4}", Name = $"out/{i}.bin", Size = i, At = DateTime.Now,
                    })
                    .ToList(),
                Directories = Enumerable.Range(0, ProjectIndex.MaxDirectoriesPerProject + 10)
                    .Select(i => $@"E:\d{i}").ToList(),
            };
            var bounded274 = ProjectIndex.Merge(null, many274);
            var okBound274 = bounded274.Artifacts.Count == ProjectIndex.MaxArtifactsPerProject
                             && bounded274.Directories.Count == ProjectIndex.MaxDirectoriesPerProject;
            Console.WriteLine($"  上界（产出 {ProjectIndex.MaxArtifactsPerProject} / 目录 {ProjectIndex.MaxDirectoriesPerProject}）: {(okBound274 ? "OK" : "FAIL")}");

            // ③ 采集知识分类：目录里有什么就是什么（不读正文），目录不存在给空表
            var knowledge274 = Path.Combine(indexRoot274, "knowledge-src");
            Directory.CreateDirectory(knowledge274);
            File.WriteAllText(Path.Combine(knowledge274, "逆向经验.md"), "# 正文不该进索引", Encoding.UTF8);
            File.WriteAllText(Path.Combine(knowledge274, "7z用法.md"), "# 另一篇", Encoding.UTF8);
            File.WriteAllText(Path.Combine(knowledge274, "notes.txt"), "非 .md 不算分类", Encoding.UTF8);
            var topics274 = ProjectIndex.CollectKnowledgeTopics(knowledge274);
            var okTopics274 = topics274.Count == 2
                              && topics274.Contains("逆向经验") && topics274.Contains("7z用法")
                              && !topics274.Any(t => t.Contains("正文"));
            var okTopicsMissing274 = ProjectIndex.CollectKnowledgeTopics(
                Path.Combine(indexRoot274, "no-such-dir")).Count == 0;
            Console.WriteLine($"  采集知识分类（只取分类名/不存在给空表）: {(okTopics274 && okTopicsMissing274 ? "OK" : "FAIL")}");

            // ④ 采集产出指纹：取 AfterHash（改动时已算过，不重复读盘）、跳过已删除的文件、
            //    同哈希只留一条、按编号新到旧
            var outA274 = Path.Combine(indexRoot274, "out-a.bin");
            var outB274 = Path.Combine(indexRoot274, "out-b.bin");
            File.WriteAllBytes(outA274, new byte[10]);
            File.WriteAllBytes(outB274, new byte[20]);
            var entries274 = new[]
            {
                new FileChangeEntry
                {
                    Id = 1, Action = "写入文件", FullPath = outA274, RelPath = "out-a.bin",
                    At = new DateTime(2026, 11, 15, 8, 0, 0), ExistedBefore = false,
                    AfterHash = "HASH-A", Undoable = false,
                },
                new FileChangeEntry
                {
                    Id = 2, Action = "写入文件", FullPath = outA274, RelPath = "out-a.bin",
                    At = new DateTime(2026, 11, 16, 8, 0, 0), ExistedBefore = true,
                    AfterHash = "HASH-A", Undoable = false,
                },
                new FileChangeEntry
                {
                    Id = 3, Action = "写入文件", FullPath = outB274, RelPath = "out-b.bin",
                    At = new DateTime(2026, 11, 17, 8, 0, 0), ExistedBefore = false,
                    AfterHash = "HASH-B", Undoable = false,
                },
                new FileChangeEntry
                {
                    Id = 4, Action = "删除文件", FullPath = Path.Combine(indexRoot274, "gone.bin"),
                    RelPath = "gone.bin", At = new DateTime(2026, 11, 18, 8, 0, 0),
                    ExistedBefore = true, AfterHash = "HASH-GONE", Undoable = false,
                },
                new FileChangeEntry
                {
                    Id = 5, Action = "删除文件", FullPath = outB274, RelPath = "out-b.bin",
                    At = new DateTime(2026, 11, 18, 9, 0, 0), ExistedBefore = true,
                    AfterHash = null, Undoable = false,     // 删掉后没有哈希
                },
            };
            var artifacts274 = ProjectIndex.CollectArtifacts(entries274);
            var okArtifacts274 = artifacts274.Count == 2
                                 && artifacts274[0].Sha256 == "HASH-B" && artifacts274[0].Size == 20
                                 && artifacts274[1].Sha256 == "HASH-A" && artifacts274[1].Size == 10
                                 && !artifacts274.Any(a => a.Sha256 == "HASH-GONE");
            Console.WriteLine($"  采集产出指纹（按新到旧/去重/跳过已删）: {(okArtifacts274 ? "OK" : "FAIL")}");

            // ⑤ 落盘往返 + 坏文件当缓存失效（读不到就当没登记，绝不抛）
            var records274 = new[]
            {
                new ProjectIndex.ProjectRecord
                {
                    Key = "proj-a-11111111", Path = @"E:\work\proj-a", Title = "解包 Wise",
                    LastActive = new DateTime(2026, 11, 18, 9, 0, 0),
                    KnowledgeTopics = ["逆向经验"],
                    Artifacts =
                    [
                        new ProjectIndex.ArtifactRecord
                        {
                            Sha256 = "AAAA1111BBBB2222", Name = "samples/wise.exe",
                            Size = 28_000_000, At = new DateTime(2026, 11, 18, 9, 0, 0),
                        },
                    ],
                },
                new ProjectIndex.ProjectRecord
                {
                    Key = "proj-b-22222222", Path = @"E:\work\proj-b", Title = "旧的一次",
                    LastActive = new DateTime(2026, 10, 1, 9, 0, 0),
                    KnowledgeTopics = ["7z 用法"],
                },
                new ProjectIndex.ProjectRecord     // 只有路径、还没做过事：不该进提示
                {
                    Key = "proj-c-33333333", Path = @"E:\work\proj-c",
                    LastActive = new DateTime(2026, 11, 18, 10, 0, 0),
                },
            };
            foreach (var r in records274) ProjectIndex.Save(indexRoot274, r);
            var loaded274 = ProjectIndex.Load(ProjectIndex.FilePath(indexRoot274, "proj-a-11111111"));
            var okRoundTrip274 = loaded274 is not null
                                 && loaded274.Path == @"E:\work\proj-a"
                                 && loaded274.KnowledgeTopics.SequenceEqual(["逆向经验"])
                                 && loaded274.Artifacts.Count == 1
                                 && loaded274.Artifacts[0].Sha256 == "AAAA1111BBBB2222";
            var brokenFile274 = Path.Combine(indexRoot274, "broken-44444444.json");
            File.WriteAllText(brokenFile274, "{ 这不是 JSON", Encoding.UTF8);
            var badVersionFile274 = Path.Combine(indexRoot274, "oldver-55555555.json");
            File.WriteAllText(badVersionFile274,
                "{\"version\":999,\"key\":\"oldver-55555555\",\"path\":\"E:\\\\x\"}", Encoding.UTF8);
            var okCache274 = ProjectIndex.Load(brokenFile274) is null
                             && ProjectIndex.Load(badVersionFile274) is null
                             && ProjectIndex.Load(Path.Combine(indexRoot274, "nope.json")) is null;
            Console.WriteLine($"  落盘往返 / 坏文件当缓存失效: {(okRoundTrip274 && okCache274 ? "OK" : "FAIL")}");

            // ⑥ 读其他项目：跳过自己、跳过没做过事的、按最近活动倒序
            var others274 = ProjectIndex.ReadOthers(indexRoot274, "proj-a-11111111");
            var okOthers274 = others274.Count == 1
                              && others274[0].Key == "proj-b-22222222"
                              && !others274.Any(r => r.Key == "proj-c-33333333");
            Console.WriteLine($"  读其他项目（跳过自己/跳过空卡/倒序）: {(okOthers274 ? "OK" : "FAIL")}");

            // ⑦ 渲染：给的是**线索**（路径 / 分类 / 短哈希 / 相对时间），不给正文；
            //    没有其他项目时返回空串（调用方据此不注入那一节）
            var overview274 = ProjectIndex.FormatOverview(
                [ProjectIndex.Load(ProjectIndex.FilePath(indexRoot274, "proj-a-11111111"))!], indexRoot274);
            var okOverview274 = overview274.Contains(@"E:\work\proj-a", StringComparison.Ordinal)
                                && overview274.Contains("逆向经验", StringComparison.Ordinal)
                                && overview274.Contains("aaaa1111bbbb", StringComparison.Ordinal)  // 短哈希，够比对
                                && overview274.Contains("sha256", StringComparison.Ordinal)
                                && overview274.Contains("解包 Wise", StringComparison.Ordinal)      // 会话标题透露做过什么
                                && !overview274.Contains("正文不该进索引", StringComparison.Ordinal)
                                && overview274.Contains("别从零摸索", StringComparison.Ordinal)   // 明确要求先查
                                && overview274.Contains("不要照搬结论", StringComparison.Ordinal); // 但必须自己确认
            var okOverviewEmpty274 = ProjectIndex.FormatOverview([], indexRoot274) == ""
                                     && ProjectIndex.FormatOverview(null, indexRoot274) == "";
            Console.WriteLine($"  渲染（路径/分类/短哈希/相对时间，无正文）: {(okOverview274 && okOverviewEmpty274 ? "OK" : "FAIL")}");

            // ⑦b 只有会话标题（只读分析类任务，没写文件也没沉淀知识）也算线索；
            //     项目多时受字符上限约束，超出按最近活动截断（系统提示每轮全文发送，不能无限长）
            var titleOnly274 = new ProjectIndex.ProjectRecord
            {
                Key = "proj-t-77777777", Path = @"E:\work\proj-t", Title = "逆向分析一个安装包",
                LastActive = DateTime.Now,
            };
            var manyProjects274 = Enumerable.Range(0, 40)
                .Select(i => new ProjectIndex.ProjectRecord
                {
                    Key = $"bulk-{i:D2}", Path = $@"E:\work\bulk-{i:D2}",
                    Title = new string('长', 60), LastActive = DateTime.Now.AddDays(-i),
                })
                .ToList();
            var capped274 = ProjectIndex.FormatOverview(manyProjects274, indexRoot274);
            var okTitle274 = ProjectIndex.HasReusableContent(titleOnly274)
                             && !ProjectIndex.HasReusableContent(
                                 new ProjectIndex.ProjectRecord { Key = "empty", Path = @"E:\x" })
                             && capped274.Length <= ProjectIndex.MaxOverviewChars + 8   // 留最后一行的余量
                             && capped274.Contains("bulk-00", StringComparison.Ordinal)  // 最近的留下来了
                             && !capped274.Contains("bulk-39", StringComparison.Ordinal)
                             && capped274.Contains("另有", StringComparison.Ordinal);     // 截断要明说
            Console.WriteLine($"  标题也算线索 / 字符上限截断: {(okTitle274 ? "OK" : "FAIL")}");

            // ⑧ 时间描述与短哈希（纯函数）
            var now274 = new DateTime(2026, 11, 18, 12, 0, 0);
            var okAge274 = ProjectIndex.DescribeAge(now274, now274) == "今天"
                           && ProjectIndex.DescribeAge(new DateTime(2026, 11, 17, 23, 0, 0), now274) == "昨天"
                           && ProjectIndex.DescribeAge(new DateTime(2026, 11, 8, 9, 0, 0), now274) == "10 天前"
                           && ProjectIndex.DescribeAge(new DateTime(2026, 1, 2, 9, 0, 0), now274) == "2026-01-02"
                           && ProjectIndex.DescribeAge(default, now274) == "时间未知"
                           && ProjectIndex.ShortHash("ABCDEF0123456789") == "abcdef012345"
                           && ProjectIndex.ShortHash("abc") == "abc"
                           && ProjectIndex.ShortHash(null) == "";
            Console.WriteLine($"  时间描述与短哈希: {(okAge274 ? "OK" : "FAIL")}");

            // ⑨ 索引目录位置：默认在用户级 ~/.skagent/_index（与各项目目录平级），
            //    配置了 StateDir（单项目自有目录）时退化到它里面，绝不往工作目录里塞文件
            var fakeHome274 = Path.Combine(indexRoot274, "home");
            var defaultDir274 = StateRoot.IndexDir(@"E:\work\proj-a", "", fakeHome274);
            var customDir274 = StateRoot.IndexDir(@"E:\work\proj-a",
                Path.Combine(indexRoot274, "custom-state"), fakeHome274);
            var okIndexDir274 = defaultDir274 == Path.Combine(fakeHome274, ".skagent", "_index")
                                 && customDir274 == Path.Combine(indexRoot274, "custom-state", "_index")
                                 && defaultDir274 == Path.Combine(
                                     Path.GetDirectoryName(StateRoot.Resolve(@"E:\work\proj-a", "", fakeHome274))!,
                                     "_index");
            Console.WriteLine($"  索引目录位置（默认用户级/StateDir 内）: {(okIndexDir274 ? "OK" : "FAIL")}");

            var ok274 = okMerge274 && okBound274 && okTopics274 && okTopicsMissing274 && okArtifacts274
                        && okRoundTrip274 && okCache274 && okOthers274 && okOverview274
                        && okOverviewEmpty274 && okTitle274 && okAge274 && okIndexDir274;
            Console.WriteLine($"  【测试 3.274】{(ok274 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(indexRoot274, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.275 知识分类名不合法时，程序直接算出合法名，别让模型再猜一次
    //       来自会话 20261117-162111：模型想记「Web Office开发经验」，被校验拒了（空格不合法），
    //       错误提示只复述了规则，模型只好再发起一次调用去猜「WebOffice开发经验」。
    //       这条路**完全确定**——去掉非法字符即可，没有任何歧义，属于「程序能算的别让模型猜」。
    //       约束：文案前缀「分类名不合法: 」必须原样保留（<see cref="ToolFailure"/> 据此判失败）。
    // -----------------------------------------------------------------
    static void TestCategorySuggestion275()
    {
        Console.WriteLine("【测试 3.275】知识分类名非法时直接给出合法名");

        // ① 本次事故原文：空格去掉即可用
        var sug275 = KnowledgePlugin.SuggestCategory("Web Office开发经验");
        var okIncident275 = sug275 == "WebOffice开发经验"
                            && KnowledgePlugin.SanitizeCategory(sug275) == sug275;

        // ② 其余常见非法字符：空格 / 点 / 斜杠 / 括号 / 冒号一律去掉，字母数字原样保留；
        //    这同时是路径穿越的兜底——`../evil` 提出来的候选是 `evil`，不含任何分隔符。
        var okStrip275 =
            KnowledgePlugin.SuggestCategory("../evil") == "evil"
            && KnowledgePlugin.SuggestCategory("网络 知识") == "网络知识"
            && KnowledgePlugin.SuggestCategory("  Net:Work(1)  ") == "NetWork1"
            && KnowledgePlugin.SuggestCategory("python开发经验") is null;      // 本来就合法 → 不必提示

        // ③ 修不出东西（全是符号）返回 null；空/空白同样 null——此时错误提示退回「只说规则」，不硬造名字
        var okNull275 = KnowledgePlugin.SuggestCategory("!!!") is null
                        && KnowledgePlugin.SuggestCategory("") is null
                        && KnowledgePlugin.SuggestCategory("   ") is null
                        && KnowledgePlugin.SuggestCategory(null) is null;

        // ④ 超长：与校验同为 32 字符上限，截断后的候选必须仍然合法
        var longInput275 = new string('a', 40);
        var sugLong275 = KnowledgePlugin.SuggestCategory(longInput275);
        var okLong275 = sugLong275 is { Length: 32 }
                        && KnowledgePlugin.SanitizeCategory(sugLong275) == sugLong275;

        Console.WriteLine($"  事故原文 → 合法名: {(okIncident275 ? "OK" : "FAIL")}");
        Console.WriteLine($"  去掉非法字符（穿越路径/空格/标点）: {(okStrip275 ? "OK" : "FAIL")}");
        Console.WriteLine($"  修不出来时不硬造: {(okNull275 ? "OK" : "FAIL")}");
        Console.WriteLine($"  超长截断到 32: {(okLong275 ? "OK" : "FAIL")}");

        // ⑤ 工具返回的文案：前缀不变（ToolFailure 据此判失败）、把合法名连同「直接用」一起给出；
        //    一次性给出名字，模型下一轮就能成功，不必再发一次试探性调用。
        var knowRoot275 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_275_" + Guid.NewGuid().ToString("N")[..8]);
        var okMessage275 = false;
        try
        {
            var kp275 = new KnowledgePlugin(knowRoot275);
            var note275 = kp275.NoteKnowledge("Web Office开发经验", "记一条经验");
            var read275 = kp275.ReadKnowledge("Web Office开发经验");
            var noteUnfixable275 = kp275.NoteKnowledge("!!!", "记一条经验");

            okMessage275 =
                note275.StartsWith("分类名不合法: ", StringComparison.Ordinal)
                && note275.Contains("WebOffice开发经验", StringComparison.Ordinal)
                && note275.Contains("直接用", StringComparison.Ordinal)
                && ToolFailure.IsFailure("note_knowledge", note275)
                // read_knowledge 不重复规则说明（它没有写盘，纯读取时夹带规则只会添噪），
                // 但合法名同样要给——否则模型还是得猜。
                && read275.StartsWith("分类名不合法: ", StringComparison.Ordinal)
                && read275.Contains("WebOffice开发经验", StringComparison.Ordinal)
                && !read275.Contains("仅允许", StringComparison.Ordinal)
                // 修不出名字时退回「只说规则」，且仍是失败文案
                && noteUnfixable275.StartsWith("分类名不合法: ", StringComparison.Ordinal)
                && noteUnfixable275.Contains("仅允许", StringComparison.Ordinal)
                && ToolFailure.IsFailure("note_knowledge", noteUnfixable275);
            Console.WriteLine($"  note: {note275}");
            Console.WriteLine($"  read: {read275}");
        }
        finally
        {
            try { Directory.Delete(knowRoot275, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
        Console.WriteLine($"  错误提示直接给出可用分类名: {(okMessage275 ? "OK" : "FAIL")}");

        var ok275 = okIncident275 && okStrip275 && okNull275 && okLong275 && okMessage275;
        Console.WriteLine($"  【测试 3.275】{(ok275 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.277 「直接给出合法名」推广到共用目录名规则的其余三处（技能 / 外部工具 / MCP 服务器）
    //       3.275 修的是知识库分类名；同一套毛病在别处同样存在——名字都是模型传的，
    //       非法时只回一句规则，模型只能再发一次调用去猜。三处的规则完全相同
    //       （`^[a-z0-9][a-z0-9_\-]{0,63}$`），因此抽成 `NameSuggestion.Suggest` 一个纯函数。
    //       约束：各工具的失败前缀（`技能创建失败：` / `工具名不合法: ` / `服务器名不合法: `）原样保留，
    //       `ToolFailure.FailurePrefixes` 靠它们判 isError。
    // -----------------------------------------------------------------
    // -----------------------------------------------------------------
    // 3.278 git 的非 ASCII 路径不能出现八进制转义
    //       用户报告：AOT 版 `!git status` 里中文文件名显示成 `"1113\346\243\200…"`。
    //       根因不是 AOT（非 AOT 版同样复现），而是 git 的 core.quotepath 默认为 true：
    //       非 ASCII 路径一律转成 C 风格八进制转义。它同时坏了两件事——
    //         ① 终端/模型看到的是乱码；
    //         ② 该转义串被 CommitPlanner / PullRequestPlanner 原样当成路径，
    //            中文文件的 /commit 路径匹配直接落空。
    //       修法分两层：程序化调用 git 加 `-c core.quotepath=false`（GitPlugin 唯一出口），
    //       任意命令文本（!shell、run_command、后台命令）用 git 官方的 GIT_CONFIG_COUNT 环境变量注入。
    //       解析层再补一次 C 字符串还原，兜住「带空格/引号的文件名」这种 git 仍会加引号的情形。
    // -----------------------------------------------------------------
    static async Task TestGitPathEncoding278()
    {
        Console.WriteLine("【测试 3.278】git 路径按原样输出（中文文件名不再是八进制转义）");

        // ① 参数注入：每次 git 调用都带 -c core.quotepath=false，且不改动调用方传入的列表
        var original278 = new[] { "status", "--porcelain" };
        var injected278 = GitPlugin.WithPathDisplayArgs(original278);
        var okArgs278 =
            injected278.Count == original278.Length + 2
            && injected278[0] == "-c"
            && injected278[1] == "core.quotepath=false"
            && injected278[2] == "status" && injected278[3] == "--porcelain"
            && GitPlugin.WithPathDisplayArgs([]).SequenceEqual(["-c", "core.quotepath=false"])
            && original278.Length == 2;   // 原列表没被改
        Console.WriteLine($"  程序化调用补 -c core.quotepath=false: {(okArgs278 ? "OK" : "FAIL")}");

        // ② 环境变量注入：给「任意命令文本」那条路用；已有 GIT_CONFIG_COUNT 时接着序号往后加
        static System.Diagnostics.ProcessStartInfo Psi278() => new("git");
        var plain278 = Psi278();
        ProcessRunner.UseUtf8PathDisplay(plain278);
        var existing278 = Psi278();
        existing278.Environment["GIT_CONFIG_COUNT"] = "2";
        existing278.Environment["GIT_CONFIG_KEY_0"] = "user.name";
        existing278.Environment["GIT_CONFIG_VALUE_0"] = "keep-me";
        ProcessRunner.UseUtf8PathDisplay(existing278);
        var okEnv278 =
            plain278.Environment["GIT_CONFIG_COUNT"] == "1"
            && plain278.Environment["GIT_CONFIG_KEY_0"] == "core.quotepath"
            && plain278.Environment["GIT_CONFIG_VALUE_0"] == "false"
            && existing278.Environment["GIT_CONFIG_COUNT"] == "3"
            && existing278.Environment["GIT_CONFIG_KEY_2"] == "core.quotepath"
            && existing278.Environment["GIT_CONFIG_VALUE_2"] == "false"
            // 用户原有的那条不能被顶掉
            && existing278.Environment["GIT_CONFIG_KEY_0"] == "user.name"
            && existing278.Environment["GIT_CONFIG_VALUE_0"] == "keep-me";
        Console.WriteLine($"  任意命令文本走 GIT_CONFIG_* 环境变量: {(okEnv278 ? "OK" : "FAIL")}");

        // ③ C 字符串还原：八进制按字节还原后才是中文（逐字符还原会得到一串拉丁字母）
        var okUnquote278 =
            CommitPlanner.UnquotePath("\"\\350\\257\\201\\346\\230\\216\\344\\270\\255\\346\\226\\207.txt\"") == "证明中文.txt"
            && CommitPlanner.UnquotePath("\"带 空格.txt\"") == "带 空格.txt"        // 只去引号
            && CommitPlanner.UnquotePath("裸路径.txt") == "裸路径.txt"              // 没引号原样返回
            && CommitPlanner.UnquotePath("\"a\\\\b.txt\"") == "a\\b.txt"            // \\ → \
            && CommitPlanner.UnquotePath("\"q\\\"uote.txt\"") == "q\"uote.txt"      // \" → "
            && CommitPlanner.UnquotePath("\"tab\\there.txt\"") == "tab\there.txt"  // \t → TAB
            && CommitPlanner.UnquotePath("\"\\344\\270\\255x\"") == "中x"           // 3 字节一个汉字
            && CommitPlanner.UnquotePath("") == ""
            && CommitPlanner.UnquotePath(null) == "";
        Console.WriteLine($"  C 字符串还原（八进制/反斜杠/引号/TAB）: {(okUnquote278 ? "OK" : "FAIL")}");

        // ④ numstat 的重命名路径：两侧各自还原，中间的 ` => ` 保留
        var okNumStat278 =
            PullRequestPlanner.UnquoteRenamePath("\"\\344\\270\\255.md\" => \"\\350\\213\\261.md\"") == "中.md => 英.md"
            // 公共前缀简写：一侧裸、一侧带引号，裸侧不动
            && PullRequestPlanner.UnquoteRenamePath("dir/a.md => \"dir/带 空格.md\"") == "dir/a.md => dir/带 空格.md"
            && PullRequestPlanner.UnquoteRenamePath("\"带 空格.md\"") == "带 空格.md";
        Console.WriteLine($"  numstat 重命名两侧分别还原: {(okNumStat278 ? "OK" : "FAIL")}");

        // ④b 引号内的 ` -> ` 不是分隔符：文件名本身就叫 `a -> b.txt`
        var okArrow278 =
            CommitPlanner.ParseStatus("R  \"a -> b.txt\" -> \"c.txt\"") is
                [{ Path: "c.txt", OldPath: "a -> b.txt" }]
            && CommitPlanner.ParseStatus("R  \"带 空格 -> 旧.md\" -> \"新.md\"") is
                [{ Path: "新.md", OldPath: "带 空格 -> 旧.md" }]
            // 两侧都被引号包住时也一样
            && CommitPlanner.ParseStatus("R  \"old -> x.txt\" -> \"new -> y.txt\"") is
                [{ Path: "new -> y.txt", OldPath: "old -> x.txt" }];
        Console.WriteLine($"  引号内的 ' -> ' 不当作重命名分隔符: {(okArrow278 ? "OK" : "FAIL")}");

        // ⑤ 真仓库端到端：新建中文文件 → status 解析出的路径与磁盘一致 → 按该路径 add + commit
        var repo278 = Path.Combine(Path.GetTempPath(), "skagent-e2e-278-" + Guid.NewGuid().ToString("N")[..8]);
        var okReal278 = false;
        var okGit278 = true;
        try
        {
            Directory.CreateDirectory(repo278);
            var git278 = new GitPlugin(repo278);
            var init278 = await git278.ExecuteAsync(["init", "-q"]);
            if (init278.Error is not null)
            {
                okGit278 = false;
                Console.WriteLine($"  [跳过真仓库部分] {init278.Error}");
            }
            else
            {
                await git278.ExecuteAsync(["config", "user.name", "SKAgent Test"]);
                await git278.ExecuteAsync(["config", "user.email", "test@example.com"]);

                var chineseName = "1113检测.txt";
                var spacedName = "带 空格.txt";
                File.WriteAllText(Path.Combine(repo278, chineseName), "x\n", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(repo278, spacedName), "y\n", new UTF8Encoding(false));

                var st278 = await git278.ExecuteAsync(["status", "--porcelain", "--untracked-files=all"]);
                var parsed278 = CommitPlanner.ParseStatus(st278.Stdout);
                var paths278 = parsed278.Select(f => f.Path).ToList();
                var selected278 = CommitPlanner.SelectByPaths(parsed278, [chineseName], out var missing278);

                var addArgs278 = new List<string> { "add", "-A", "--" };
                addArgs278.AddRange(selected278.Select(f => f.Path));
                var add278 = await git278.ExecuteAsync(addArgs278);
                var commit278 = await git278.ExecuteAsync(["commit", "-m", "feat: 中文文件"]);

                // numstat 与 log 的文件路径也不该带转义
                var numstat278 = await git278.ExecuteAsync(["diff", "--numstat", "HEAD~0"]);
                var logNames278 = await git278.ExecuteAsync(["log", "-1", "--name-only", "--format="]);

                okReal278 =
                    paths278.Contains(chineseName)
                    && paths278.Contains(spacedName)
                    && selected278.Count == 1 && missing278.Count == 0
                    && add278.Ok && commit278.Ok
                    // 原始 stdout 里也不该再出现八进制转义（这是用户直接看到的那一层）
                    && !st278.Stdout.Contains("\\346", StringComparison.Ordinal)
                    && !logNames278.Stdout.Contains("\\346", StringComparison.Ordinal)
                    && !numstat278.Stdout.Contains("\\346", StringComparison.Ordinal)
                    && logNames278.Stdout.Contains(chineseName, StringComparison.Ordinal);

                Console.WriteLine($"  status 解析: {string.Join(" | ", paths278)}");
            }
        }
        finally
        {
            try { Directory.Delete(repo278, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
        Console.WriteLine(okGit278
            ? $"  真仓库：中文路径可解析且能按路径提交: {(okReal278 ? "OK" : "FAIL")}"
            : "  真仓库：跳过（git 不在 PATH）");

        var ok278 = okArgs278 && okEnv278 && okUnquote278 && okNumStat278 && okArrow278 && okReal278;
        Console.WriteLine($"  【测试 3.278】{(ok278 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.279 MCP 连接失败别说乱码、别沉默
    //       现象：uvx 没装时启动只打出一行
    //         x [MCP] 连接服务器 [sqlite] 失败: MCP server process exited unexpectedly (exit code: 1)
    //           Server's stderr tail:
    //           'uvx' �����ڲ����ⲿ���Ҳ���ǿ����еĳ���
    //       根因不在 AOT：ModelContextProtocol 2.2.0 把子进程 stderr 交给客户端时**固定按
    //       UTF-8 解码**，StdioClientTransportOptions 也没有任何编码选项（已反射确认）。
    //       中文 Windows 的 cmd 按 GBK 写，到我们手里只剩 U+FFFD，原文不可逆。
    //       修法遵循「能算的别问别人」：
    //         ① 裸命令名 + PATH 里查不到 → 子进程压根没启动，程序直接给出确定结论；
    //         ② 其余情形保留可读部分，把含替换符的行去掉并注明省略了几行；
    //         ③ Python 系启动命令补 PYTHONIOENCODING=utf-8，让它一开始就写 UTF-8；
    //         ④ 配置缺 command/endpoint 时不再是「静默 return null」。
    // -----------------------------------------------------------------
    static void TestMcpFailureMessage279()
    {
        Console.WriteLine("【测试 3.279】MCP 连接失败：给出确定性原因，不甩乱码也不沉默");

        static McpServerConfig Stdio279(string? command) =>
            new() { Name = "probe", Transport = McpTransportType.Stdio, Command = command };

        // ① 裸命令名识别：只有「单个词」才敢下 PATH 结论
        var okBare279 =
            McpPlugin.IsBareCommandName("uvx")
            && McpPlugin.IsBareCommandName("npx")
            && !McpPlugin.IsBareCommandName("C:\\tools\\uvx.exe")      // 带路径 → 按路径判断，不臆断
            && !McpPlugin.IsBareCommandName("./uvx")
            && !McpPlugin.IsBareCommandName("cmd.exe /c uvx")          // 带参数 → 可能是整串写法
            && !McpPlugin.IsBareCommandName("\"C:\\Program Files\\x.exe\"")
            && !McpPlugin.IsBareCommandName("")
            && !McpPlugin.IsBareCommandName(null);
        Console.WriteLine($"  裸命令名判定: {(okBare279 ? "OK" : "FAIL")}");

        // ② 命令不在 PATH：确定结论，且**不提**那个乱码的 stderr
        var missingName279 = "skagent-definitely-absent-cmd-279";
        var cause279 = McpPlugin.DescribeFailureCause(Stdio279(missingName279),
            new InvalidOperationException("Server's stderr tail:\n'x' 不是内部或外部命令\xEF\xBF\xBD"));
        var okCause279 =
            cause279.Contains(missingName279, StringComparison.Ordinal)
            && cause279.Contains("不在 PATH 中", StringComparison.Ordinal)
            && cause279.Contains("完整路径", StringComparison.Ordinal)
            && !cause279.Contains('�')
            && !cause279.Contains("stderr tail", StringComparison.Ordinal);
        Console.WriteLine($"  命令不在 PATH → 直接说清楚: {(okCause279 ? "OK" : "FAIL")}");

        // ②b 命令名自带扩展名（cmd.exe）时不能被拼成 cmd.exe.EXE 判成「没装」
        //     —— /doctor 与这里的失败诊断共用 CommandExists，误判成「没装」比不检查更误导。
        var okExt279 = !OperatingSystem.IsWindows()
            || (ComponentInventory.CommandExists("cmd.exe")
                && ComponentInventory.CommandExists("cmd.EXE")
                // 真不存在的带扩展名命令仍要判 false（别把判断放宽成永远为真）
                && !ComponentInventory.CommandExists("skagent-absent-cmd-279.exe"));
        Console.WriteLine($"  带扩展名的命令按原名查 PATH（cmd.exe）: {(okExt279 ? "OK" : "FAIL")}");

        // ③ 带路径的 command 不走 PATH 结论（路径不存在时也别谎称「不在 PATH」）
        var pathCmd279 = Path.Combine(Path.GetTempPath(), "skagent-279-no-such-dir", "srv.exe");
        var withPath279 = McpPlugin.DescribeFailureCause(Stdio279(pathCmd279),
            new IOException("connection closed unexpectedly"));
        var okWithPath279 = withPath279.Contains("connection closed unexpectedly", StringComparison.Ordinal);
        Console.WriteLine($"  带路径的 command 不套 PATH 结论: {(okWithPath279 ? "OK" : "FAIL")}");

        // ④ 混入替换符时：保留可读行、丢掉乱码行、注明省略，且不留下「以下是输出」的空引导
        var fffd279 = "\uFFFD";
        var stripped279 = McpPlugin.StripUndecodable(
            "MCP server process exited unexpectedly (exit code: 1)\n"
            + "Server's stderr tail:\n"
            + $"'{fffd279}' 不是内部或外部命令\n"
            + "Traceback (most recent call last):");
        var okStrip279 =
            stripped279.Contains("exit code: 1", StringComparison.Ordinal)
            && stripped279.Contains("Traceback", StringComparison.Ordinal)
            && !stripped279.Contains('�')
            && stripped279.Contains("1 行", StringComparison.Ordinal)     // 说清省略了几行
            && !stripped279.Contains("stderr tail", StringComparison.Ordinal);
        Console.WriteLine($"  乱码行剔除并如实注明: {(okStrip279 ? "OK" : "FAIL")}");

        // ④b 有输出没能还原时，把「自己跑一遍看看」的命令原样给出来（命令 + 参数都来自配置）
        var replay279 = McpPlugin.DescribeFailureCause(
            new McpServerConfig
            {
                Name = "probe",
                Transport = McpTransportType.Stdio,
                Command = "cmd.exe",
                Arguments = ["/d", "/c", "echo 不是UTF-8 & exit 1"],
            },
            new InvalidOperationException("process exited\n" + fffd279));
        var okReplay279 =
            replay279.Contains("查看原始报错", StringComparison.Ordinal)
            // 含空格的参数要加引号，否则照抄到终端会拆成两个参数
            && replay279.Contains("\"echo 不是UTF-8 & exit 1\"", StringComparison.Ordinal)
            && replay279.Contains("cmd.exe /d /c", StringComparison.Ordinal);
        Console.WriteLine($"  给出可在终端复现的命令: {(okReplay279 ? "OK" : "FAIL")}");

        // ⑤ 没有替换符时原样保留（别把可读的英文报错也吃掉）；全乱时也要给一句可读的话
        var okPlain279 =
            McpPlugin.StripUndecodable("plain error") == "plain error"
            && McpPlugin.StripUndecodable("  ") == "服务器未给出错误信息"
            && McpPlugin.StripUndecodable(null) == "服务器未给出错误信息"
            && McpPlugin.StripUndecodable($"{fffd279}{fffd279}") is { Length: > 0 } allBad279
            && !allBad279.Contains('�');
        Console.WriteLine($"  无乱码原样保留 / 全乱码仍给结论: {(okPlain279 ? "OK" : "FAIL")}");

        // ⑥ 配置不完整不再静默：stdio 缺 command、http 缺 endpoint 都点名缺哪一项
        var okIncomplete279 =
            McpPlugin.DescribeConfigIncomplete(Stdio279(null)) is { } s279
            && s279.Contains("[probe]", StringComparison.Ordinal)
            && s279.Contains("command", StringComparison.Ordinal)
            && McpPlugin.DescribeConfigIncomplete(
                   new McpServerConfig { Name = "probe", Transport = McpTransportType.Http }) is { } h279
            && h279.Contains("endpoint", StringComparison.Ordinal);
        Console.WriteLine($"  配置缺字段写明缺哪项: {(okIncomplete279 ? "OK" : "FAIL")}");

        // ⑦ Python 系启动命令才补 PYTHONIOENCODING；别的命令不掺和
        var okPython279 =
            McpPlugin.IsPythonLaunched("uvx")
            && McpPlugin.IsPythonLaunched("python3")
            && McpPlugin.IsPythonLaunched("C:\\Python312\\python.exe")
            && McpPlugin.IsPythonLaunched("/usr/bin/python")
            && !McpPlugin.IsPythonLaunched("node")
            && !McpPlugin.IsPythonLaunched("npx")
            && !McpPlugin.IsPythonLaunched("dotnet");
        Console.WriteLine($"  Python 系命令识别（用于固定 stdio 编码）: {(okPython279 ? "OK" : "FAIL")}");

        var ok279 = okBare279 && okCause279 && okWithPath279 && okStrip279 && okReplay279
            && okPlain279 && okIncomplete279 && okPython279 && okExt279;
        Console.WriteLine($"  【测试 3.279】{(ok279 ? "全部 OK" : "存在失败项")}\n");
    }

    static async Task TestNameSuggestion277()
    {
        Console.WriteLine("【测试 3.277】技能/工具/MCP 服务器名非法时直接给出合法名");

        // ① 折名规则：转小写、非 [a-z0-9_] 折成连字符（连续分隔符合并）、
        //    开头必须是字母/数字、截到 64、去掉结尾连字符
        var okSuggest277 =
            NameSuggestion.Suggest("My Server") == "my-server"
            && NameSuggestion.Suggest("Web Office开发经验") == "web-office"    // 中文折成分隔符，结尾 '-' 去掉
            && NameSuggestion.Suggest("../evil") == "evil"
            && NameSuggestion.Suggest("  tool.name  ") == "tool-name"
            && NameSuggestion.Suggest("_pad") == "pad"                         // 首字符不能是 '_'
            && NameSuggestion.Suggest("9lives") is null                        // 数字开头本来就合法
            && NameSuggestion.Suggest("a  b") == "a-b"                         // 连续分隔符合并
            && NameSuggestion.Suggest("a--b") is null                          // 连字符本来就是合法字符
            && NameSuggestion.Suggest("ok-name_1") is null                     // 已经合法：返回 null
            && NameSuggestion.Suggest("  ok-name  ") == "ok-name"              // 只多了空白：去空白即可
            && NameSuggestion.Suggest("网络知识") is null                      // 修不出（全是中文）
            && NameSuggestion.Suggest("!!!") is null
            && NameSuggestion.Suggest("") is null
            && NameSuggestion.Suggest(null) is null
            && NameSuggestion.Suggest(new string('a', 80)) is { Length: 64 };
        Console.WriteLine($"  折名规则（大小写/分隔符/首字符/截断）: {(okSuggest277 ? "OK" : "FAIL")}");

        // ② 三处工具的真实文案：前缀不变、带上「直接用这个名字重试即可」、仍被判为失败
        var dir277 = Path.Combine(Path.GetTempPath(), "skagent-e2e-277-" + Guid.NewGuid().ToString("N")[..8]);
        var okMessages277 = false;
        try
        {
            var skills277 = new SkillRegistryPlugin(Path.Combine(dir277, "skills"), dir277);
            var create277 = skills277.CreateSkill("My Skill", "x", "# x");
            var edit277 = skills277.EditSkill("My Skill", "# x");
            var read277 = skills277.ReadSkill("My Skill");

            var tools277 = new ToolRegistryPlugin(Path.Combine(dir277, "tools"));
            var note277 = tools277.NoteToolUsage("My Tool", "一条经验");
            var unreg277 = tools277.UnregisterTool("My Tool");
            // run_tool 的名字校验必须排在 FindTool 之前：FindTool 遇非法名返回 null，
            // 先查它就会落到「工具未登记…可先放入 Tool/My Tool/」，反倒教模型去建非法目录。
            var run277 = await tools277.RunToolAsync("My Tool");

            var mcp277 = new McpRegistryPlugin(Path.Combine(dir277, "mcp"));
            var add277 = await mcp277.McpAddAsync("My Server", "http", endpoint: "http://127.0.0.1:1/mcp");
            var remove277 = await mcp277.McpRemoveAsync("My Server");
            // mcp_list 查不到时：合法名如实报告，非法名顺带给候选
            var listIllegal277 = mcp277.McpList("My Server");
            var listLegal277 = mcp277.McpList("no-such");

            okMessages277 =
                create277.StartsWith("技能创建失败：", StringComparison.Ordinal)
                && create277.Contains("my-skill", StringComparison.Ordinal)
                && ToolFailure.IsFailure("create_skill", create277)
                && edit277.Contains("my-skill", StringComparison.Ordinal) && ToolFailure.IsFailure("edit_skill", edit277)
                && read277.Contains("my-skill", StringComparison.Ordinal) && ToolFailure.IsFailure("read_skill", read277)
                && note277.StartsWith("工具名不合法: ", StringComparison.Ordinal)
                && note277.Contains("my-tool", StringComparison.Ordinal)
                && ToolFailure.IsFailure("note_tool_usage", note277)
                && unreg277.Contains("my-tool", StringComparison.Ordinal) && ToolFailure.IsFailure("unregister_tool", unreg277)
                && add277.StartsWith("服务器名不合法: ", StringComparison.Ordinal)
                && add277.Contains("my-server", StringComparison.Ordinal)
                && ToolFailure.IsFailure("mcp_add", add277)
                && run277.StartsWith("工具名不合法: ", StringComparison.Ordinal)
                && run277.Contains("my-tool", StringComparison.Ordinal)
                && ToolFailure.IsFailure("run_tool", run277)
                && remove277.StartsWith("服务器名不合法: ", StringComparison.Ordinal)
                && remove277.Contains("my-server", StringComparison.Ordinal)
                && ToolFailure.IsFailure("mcp_remove", remove277)
                && listIllegal277.StartsWith("未找到 MCP 服务器: My Server（", StringComparison.Ordinal)
                && listIllegal277.Contains("my-server", StringComparison.Ordinal)
                && listLegal277 == "未找到 MCP 服务器: no-such"
                // 修不出名字时退回「只说规则」，前缀与判定同样不变
                && tools277.NoteToolUsage("工具", "x").Contains("应为小写字母", StringComparison.Ordinal)
                && ToolFailure.IsFailure("note_tool_usage", tools277.NoteToolUsage("工具", "x"));
            Console.WriteLine($"  create_skill: {create277}");
            Console.WriteLine($"  note_tool_usage: {note277}");
            Console.WriteLine($"  run_tool: {run277}");
            Console.WriteLine($"  mcp_add: {add277}");
            Console.WriteLine($"  mcp_remove: {remove277}");
            Console.WriteLine($"  mcp_list: {listIllegal277}");
        }
        finally
        {
            try { Directory.Delete(dir277, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
        Console.WriteLine($"  三处工具文案带合法名且仍判失败: {(okMessages277 ? "OK" : "FAIL")}");

        var ok277 = okSuggest277 && okMessages277;
        Console.WriteLine($"  【测试 3.277】{(ok277 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.276 压缩失败要留下原因，不能只留一个结论码
    //       来自会话 20261117-162111：一次中途压缩走了 summary-error->structural
    //       （230,244 → 35,738 单位、38.5 秒），会话里只记了结论码，原因当时只写进
    //       --debug 日志，而那次没开 debug——事后完全不知道是超时、500 还是鉴权失败。
    //       现在异常类型 + 消息随 role:"compaction" 行的 error 字段一起落盘。
    //       （字段名用 error 而非 reason：后者已被「触发原因」manual / mid-turn / auto 占用。）
    // -----------------------------------------------------------------
    static void TestCompactionFailureReason276()
    {
        Console.WriteLine("【测试 3.276】压缩失败落盘原因（异常类型 + 消息）");

        // ① 结论对象带原因：成功/跳过不该凭空多出一段原因
        var failed276 = AgentService.CompactionResult.Failed("summary-error", "LlmApiException: 500 boom");
        var fellBack276 = AgentService.CompactionResult.FellBack("summary-error", "TaskCanceledException: 超时");
        var done276 = AgentService.CompactionResult.Done(structural: false);
        var okResult276 =
            failed276 is { Error: "LlmApiException: 500 boom", SummaryFailed: true, Compacted: false }
            && fellBack276 is { Error: "TaskCanceledException: 超时", Compacted: true, Structural: true }
            && fellBack276.Outcome == "summary-error->structural"
            && done276.Error is null
            && AgentService.CompactionResult.Skipped("low-gain").Error is null
            && AgentService.CompactionResult.Failed("summary-error").Error is null;   // 可选参数，旧调用点不受影响
        Console.WriteLine($"  结论对象携带原因: {(okResult276 ? "OK" : "FAIL")}");

        // ② 异常描述：保留异常类型（只有消息时，超时与 500 可能读到同一句话，复盘分不清）、
        //    沿内层异常展开、换行压平、按上限截断
        var inner276 = new InvalidOperationException("外层说明", new TimeoutException("内层超时"));
        var text276 = AgentService.DescribeException(inner276);
        var flat276 = AgentService.DescribeException(new Exception("第一行\r\n第二行"));
        var long276 = AgentService.DescribeException(new Exception(new string('x', 500)), maxChars: 40);
        var okDescribe276 =
            text276 == "InvalidOperationException: 外层说明 <- TimeoutException: 内层超时"
            && flat276 == "Exception: 第一行 第二行"
            && flat276.IndexOf('\n') < 0 && flat276.IndexOf('\r') < 0
            && long276.Length == 41 && long276.EndsWith('…')
            // 没有消息的异常只给类型名，不留下 "Type: " 这样的空尾巴
            && AgentService.DescribeException(new Exception("")) == "Exception";
        Console.WriteLine($"  异常描述（类型/内层/压平/截断）: {(okDescribe276 ? "OK" : "FAIL")}");

        // ③ 落盘 + 时间线回读：error 只在失败或有原因时才写，复盘时能直接看到为什么失败
        var dir276 = Path.Combine(Path.GetTempPath(), "skagent-e2e-276-" + Guid.NewGuid().ToString("N")[..8]);
        var okPersist276 = false;
        try
        {
            var store276 = new SessionStore(dir276);
            store276.AppendCompaction(2, 5, "mid-turn", "summary-error->structural", 38_500,
                230_244, 35_738, 96, 41, structural: true, modelRequested: true,
                error: "TaskCanceledException: The request was canceled due to the configured HttpClient.Timeout");
            store276.AppendCompaction(2, 6, "mid-turn", "summarized", 19_000, 98_000, 30_000, 60, 12,
                structural: false, modelRequested: true);

            // 按 JSON 解析而不是字符串包含：序列化器会把 `>` 之类的字符转义成 >，
            // 拿原文字面量去 Contains 会永远不命中（这正是「结论码对、断言配错」的假失败）。
            static List<JsonElement> CompactionRows276(string dir)
            {
                var files = Directory.GetFiles(dir, "*.jsonl");
                if (files.Length != 1) return [];
                var rows = new List<JsonElement>();
                foreach (var line in File.ReadAllLines(files[0], Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("role", out var role)
                        && role.ValueKind == JsonValueKind.String && role.GetString() == "compaction")
                        rows.Add(doc.RootElement.Clone());
                }
                return rows;
            }

            var files276 = Directory.GetFiles(dir276, "*.jsonl");
            var lines276 = files276.Length == 1 ? File.ReadAllLines(files276[0], Encoding.UTF8) : [];
            var rows276 = CompactionRows276(dir276);
            var failedRow276 = rows276.FirstOrDefault(r =>
                r.TryGetProperty("outcome", out var o) && o.GetString() == "summary-error->structural");
            var summarizedRow276 = rows276.FirstOrDefault(r =>
                r.TryGetProperty("outcome", out var o) && o.GetString() == "summarized");
            var report276 = SessionTimeline.Analyze(lines276);
            var finding276 = report276.Findings.FirstOrDefault(f => f.Kind == SessionTimeline.Kinds.CompactionFailed);

            okPersist276 = rows276.Count == 2
                && failedRow276.ValueKind == JsonValueKind.Object
                && failedRow276.TryGetProperty("error", out var err276)
                && err276.GetString()!.Contains("TaskCanceledException", StringComparison.Ordinal)
                // 成功那行不写 error 字段（不制造一整列 null）
                && summarizedRow276.ValueKind == JsonValueKind.Object
                && !summarizedRow276.TryGetProperty("error", out _)
                && report276.Count(SessionTimeline.Kinds.CompactionFailed) == 1
                && finding276 is not null
                && finding276.Message.Contains("TaskCanceledException", StringComparison.Ordinal);
            if (finding276 is not null) Console.WriteLine($"  时间线结论: {finding276.Message}");

            // ④ 超长原因按 200 字符截断落盘，不把会话行撑成一大坨
            var store276b = new SessionStore(Path.Combine(dir276, "long"));
            store276b.AppendCompaction(1, 1, "auto", "summary-error", 1, 1, 1, 1, 1,
                structural: false, modelRequested: true, error: new string('y', 500));
            var longRows276 = CompactionRows276(Path.Combine(dir276, "long"));
            var longError276 = longRows276.Count == 1 && longRows276[0].TryGetProperty("error", out var le)
                ? le.GetString() ?? "" : "";
            okPersist276 = okPersist276
                && longError276.Length == 201
                && longError276.StartsWith(new string('y', 200), StringComparison.Ordinal)
                && longError276.EndsWith('…');
        }
        finally
        {
            try { Directory.Delete(dir276, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
        Console.WriteLine($"  落盘可回读且成功行不带 error: {(okPersist276 ? "OK" : "FAIL")}");

        var ok276 = okResult276 && okDescribe276 && okPersist276;
        Console.WriteLine($"  【测试 3.276】{(ok276 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.280 纯文本请求不带主工具表
    //       来源：会话 20261120-144004。四次上下文压缩全部 502（网关原文
    //       "an empty reply … whole output spent on reasoning"），分别白等 45~53 秒；
    //       同一会话里还有 6 处「本来只回文本」的请求照样把 70 多个工具的 Schema
    //       （约 3.7 万字符）塞进输入。现在统一走 ChatRequestOptions.TextOnly——
    //       只发一条占位工具 + tool_choice:"none"。
    // -----------------------------------------------------------------
    static void TestTextOnlyRequest280()
    {
        Console.WriteLine("【测试 3.280】纯文本请求只发占位工具，不白带主工具表");

        var tools = new ToolRegistry([
            ToolPlugin.FromObject(new LlmProbe(), "Probe", LlmProbe.JsonOptions),
            ToolPlugin.FromObject(new LlmProbe2(), "Probe2", LlmProbe.JsonOptions),
        ]);
        var history = new ChatHistory();
        history.AddSystemMessage("你是上下文压缩助手。");
        history.AddUserMessage("请总结。");
        var fullToolCount = tools.GetFunctions().Count;
        var fullSchemaChars = tools.GetFunctions().Sum(f => f.ParametersSchema.Length + f.Description.Length);

        // ① TextOnly：请求里只有一条占位工具 + "[none]"，且不受请求里的 Tools 影响
        var textOnly = ChatRequestOptions.TextOnly(maxTokens: 2500, temperature: 0);
        var textOnlyJson = JsonNode.Parse(ChatClient.PreviewRequest("m", history, textOnly, false))!;
        var textOnlyTools = textOnlyJson["tools"]!.AsArray();
        var okTextOnly = textOnlyTools.Count == 1
            && textOnlyTools[0]!["function"]!["name"]!.GetValue<string>() == "NonInvocableTool"
            && textOnlyJson["tool_choice"]!.GetValue<string>() == "none"
            && textOnlyJson["max_completion_tokens"]!.GetValue<int>() == 2500
            && textOnlyJson["temperature"]!.GetValue<double>() == 0
            && textOnly.Tools is null;
        Console.WriteLine($"  只发占位工具 + none: {(okTextOnly ? "OK" : "FAIL")}");

        // ② 旧写法（ToolChoice.None() + Tools=全部）请��体里带了整套工具表——
        //    这条断言锁的是「为什么必须改」：两种写法的请求体差着几十个 Schema。
        var legacy = new ChatRequestOptions
        {
            Temperature = 0,
            MaxTokens = 2500,
            ToolChoice = ToolChoice.None(),
            Tools = tools,
        };
        var legacyJson = JsonNode.Parse(ChatClient.PreviewRequest("m", history, legacy, false))!;
        var legacyCount = legacyJson["tools"]!.AsArray().Count;
        var okLegacy = legacyCount == fullToolCount && legacyJson["tool_choice"]!.GetValue<string>() == "none";
        Console.WriteLine($"  旧写法确实带了 {legacyCount} 个工具（{fullSchemaChars} 字符 Schema）: {(okLegacy ? "OK" : "FAIL")}");

        // ③ 即便请求对象上挂了 Tools，TextOnly 的显式空集也照样只发占位工具
        //    （Resolve 优先用 ToolChoice 里的显式集合，不回退到 Tools）。
        var textOnlyWithRegistry = ChatRequestOptions.TextOnly(maxTokens: 100);
        var stillSmall = JsonNode.Parse(ChatClient.PreviewRequest("m", history, textOnlyWithRegistry, false))!
            ["tools"]!.AsArray().Count == 1;
        Console.WriteLine($"  TextOnly 不受 Tools 影响: {(stillSmall ? "OK" : "FAIL")}");

        // ④ 工具集收紧到空时（守卫把该类工具全禁掉）同样只发占位工具，
        //    不能退化成「带整套工具表 + tool_choice:none」——那正是本轮改掉的写法。
        var emptyAuto = JsonNode.Parse(ChatClient.PreviewRequest("m", history,
            new ChatRequestOptions { ToolChoice = ToolChoice.None(Array.Empty<ToolFunction>()), Tools = tools }, false))!;
        var okEmptyAllowed = emptyAuto["tools"]!.AsArray().Count == 1
            && emptyAuto["tool_choice"]!.GetValue<string>() == "none";
        Console.WriteLine($"  BuildToolChoice 空集走占位（不带整套表）: {(okEmptyAllowed ? "OK" : "FAIL")}");

        // ⑤ 空摘要原因：指出 finish_reason / 推理用量，别让复盘只看到 "summary-empty"
        var emptyReason = AgentService.DescribeEmptySummary(new ChatMessageContent(AuthorRole.Assistant, "")
        {
            FinishReason = "length",
            Usage = new TokenUsage(100, 2500, 0, 2500, 1),
        });
        var quietReason = AgentService.DescribeEmptySummary(new ChatMessageContent(AuthorRole.Assistant, "   "));
        // 网关什么都没给时不能虚构原因：既不说「推理用量」也不说「被截断」，
        // 而是明说「疑似上游异常」——否则又回到「四分之一的失败都写着同一句空话」。
        var okEmptyReason = emptyReason.Contains("finish_reason=length", StringComparison.Ordinal)
            && emptyReason.Contains("2500 tokens", StringComparison.Ordinal)
            && emptyReason.Contains("长度上限", StringComparison.Ordinal)
            && !quietReason.Contains("输出全花在推理上", StringComparison.Ordinal)
            && !quietReason.Contains("长度上限", StringComparison.Ordinal)
            && quietReason.Contains("疑似上游异常", StringComparison.Ordinal);
        Console.WriteLine($"  空摘要原因可复盘: {(okEmptyReason ? "OK" : "FAIL")}");

        var ok280 = okTextOnly && okLegacy && stillSmall && okEmptyAllowed && okEmptyReason;
        Console.WriteLine($"  【测试 3.280】{(ok280 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.281 会话级摘要熔断
    //       来源：会话 20261120-144004。轮内退避（MaxMidTurnSummaryFailures）只管一轮，
    //       轮首自动压缩每次照样再发一次摘要请求——四次压缩分属四个不同的轮，
    //       每次都白等 45~53 秒。熔断把「这一轮别试」推广成「这一阵子别试」，
    //       冷却期内压缩只做结构性折叠；手动 /compact 复位。
    // -----------------------------------------------------------------
    static void TestCompactionBreaker281()
    {
        Console.WriteLine("【测试 3.281】会话级摘要熔断（连续失败后冷却期内只做结构性折叠）");

        var t0 = new DateTime(2026, 11, 20, 15, 0, 0, DateTimeKind.Utc);
        var failed = AgentService.CompactionResult.Failed("summary-empty", "摘要请求返回空正文");
        var fellBack = AgentService.CompactionResult.FellBack("summary-error", "LlmApiException: 502");
        var done = AgentService.CompactionResult.Done(structural: false);
        var structuralDone = AgentService.CompactionResult.Done(structural: true);
        var skipped = AgentService.CompactionResult.Skipped("low-gain");

        // ① 一次失败还不到阈值；两次连续失败才打开
        var breaker = new CompactionBreaker();
        var okOne = !breaker.IsOpen(t0);
        breaker.Record(failed, t0);
        var okAfterOne = breaker.Failures == 1 && !breaker.IsOpen(t0);
        breaker.Record(fellBack, t0);
        var okAfterTwo = breaker.Failures == 2 && breaker.IsOpen(t0);
        Console.WriteLine($"  两次同因失败后打开: {(okOne && okAfterOne && okAfterTwo ? "OK" : "FAIL")}");

        // ② 冷却期内持续打开，过期自动放行（计数保留，再失败立刻重新打开）
        var okCooldown = breaker.IsOpen(t0 + TimeSpan.FromMinutes(9))
            && !breaker.IsOpen(t0 + CompactionBreaker.Cooldown);
        breaker.Record(failed, t0 + CompactionBreaker.Cooldown);
        var okReopen = breaker.IsOpen(t0 + CompactionBreaker.Cooldown);
        Console.WriteLine($"  冷却 {CompactionBreaker.Cooldown.TotalMinutes:0} 分钟，过期后一失败即重开: {(okCooldown && okReopen ? "OK" : "FAIL")}");

        // ③ 成功清零并解除；结构性折叠 / 跳过不发请求，不改变状态
        var beforeStructural = breaker.Failures;
        breaker.Record(structuralDone, t0 + CompactionBreaker.Cooldown);
        breaker.Record(skipped, t0 + CompactionBreaker.Cooldown);
        var okUnchanged = breaker.Failures == beforeStructural && breaker.IsOpen(t0 + CompactionBreaker.Cooldown);
        breaker.Record(done, t0 + CompactionBreaker.Cooldown);
        var okCleared = breaker.Failures == 0 && !breaker.IsOpen(t0 + CompactionBreaker.Cooldown);
        Console.WriteLine($"  成功清零、折叠/跳过不改状态: {(okUnchanged && okCleared ? "OK" : "FAIL")}");

        // ④ 手动复位（/compact）
        breaker.Record(failed, t0);
        breaker.Record(failed, t0);
        var okOpenAgain = breaker.IsOpen(t0);
        breaker.Reset();
        var okReset = !breaker.IsOpen(t0) && breaker.Failures == 0;
        Console.WriteLine($"  /compact 复位: {(okOpenAgain && okReset ? "OK" : "FAIL")}");

        // ⑤ 放行规则：熔断打开时只有手动 /compact 能发模型请求——
        //    旧实现只在 midTurn 时尊重退避，轮首自动压缩照样发请求。
        var okSource = !AgentService.AllowsModelSummary(true, manual: false, breakerOpen: true)
            && AgentService.AllowsModelSummary(true, manual: true, breakerOpen: true)
            && AgentService.AllowsModelSummary(true, manual: false, breakerOpen: false)
            && !AgentService.AllowsModelSummary(false, manual: false, breakerOpen: false);
        Console.WriteLine($"  轮首压缩同样遵守熔断（/compact 例外）: {(okSource ? "OK" : "FAIL")}");

        var ok281 = okOne && okAfterOne && okAfterTwo && okCooldown && okReopen
            && okUnchanged && okCleared && okOpenAgain && okReset && okSource;
        Console.WriteLine($"  【测试 3.281】{(ok281 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.282 决策取代（supersedes）
    //       来源：会话 20261120-144004。14:51 用户拍板「只统一，不碰契约」，
    //       15:29 又拍板「全量替换响应契约（推翻之前『不碰契约』的决定）」——
    //       旧实现只按问题原文去重，两条于是都以「不可推翻」并存，
    //       模型无法判断哪条有效，整个会话多花了 9 次 clarify + 3 次 ask_questions。
    // -----------------------------------------------------------------
    static void TestDecisionSupersede282()
    {
        Console.WriteLine("【测试 3.282】决策取代：新结论推翻旧结论后，旧结论不再作为有效约束");

        var q1 = "响应契约这块怎么处理";
        var q2 = "要不要全量替换响应契约";

        // ① 取代：旧条目移出有效列表、进作废列表；问题原文不同，靠显式 supersedes 关联
        var log = new DecisionLog();
        log.Record(q1, "只统一命名，不碰契约");
        var okFirst = log.Count == 1 && log.Superseded.Count == 0;
        log.Record(q2, "全量替换响应契约", [q1]);
        var okSuperseded = log.Count == 1
            && log.Items[0].Question == q2
            && log.Superseded.Count == 1
            && log.Superseded[0].Question == q1
            && log.Items[0].Supersedes.Count == 1;
        Console.WriteLine($"  旧结论移出有效列表: {(okFirst && okSuperseded ? "OK" : "FAIL")}");

        // ② 摘要块：有效结论与「已作废」分两节；回放时作废条目不会被当成有效结论还原
        var block = DecisionLog.FormatBlock(log.Items, log.Superseded);
        var okBlock = block.Contains("→ 全量替换响应契约", StringComparison.Ordinal)
            && block.Contains("- [已作废] " + q1, StringComparison.Ordinal)
            && block.Contains("不再有效", StringComparison.Ordinal)
            && DecisionLog.ParseBlock(block).Count == 1
            && DecisionLog.ParseBlock(block)[0].Question == q2;
        Console.WriteLine($"  摘要块标已作废且回放不还原: {(okBlock ? "OK" : "FAIL")}");

        // ③ 防御：取代不存在的问题是无害空操作；取代自己会被剔除
        var log2 = new DecisionLog();
        log2.Record(q1, "A", ["根本没有这条", q1]);
        var okDefensive = log2.Count == 1 && log2.Superseded.Count == 0;
        Console.WriteLine($"  取代不存在的条目/自我取代：{(okDefensive ? "OK" : "FAIL")}");

        // ④ 会话行落盘 → 回放：supersedes 字段要写进去，回放后旧结论仍不在有效列表里
        var dir282 = Path.Combine(Path.GetTempPath(), "skagent-e2e-282-" + Guid.NewGuid().ToString("N")[..8]);
        var okReplay = false;
        try
        {
            var store = new SessionStore(dir282);
            store.AppendDecision(q1, "只统一命名，不碰契约");
            store.AppendDecision(q2, "全量替换响应契约", [q1]);
            var file282 = Directory.GetFiles(dir282, "*.jsonl").Single();
            var lines282 = File.ReadAllLines(file282, Encoding.UTF8);
            // 会话行的非 ASCII 会按 JSON 默认转义成 \uXXXX，所以按 JSON 解析判字段，不能直接 Contains。
            var hasSupersedesKey = lines282.Any(l =>
            {
                if (!l.Contains("\"supersedes\"", StringComparison.Ordinal)) return false;
                using var doc = JsonDocument.Parse(l);
                if (!doc.RootElement.TryGetProperty("supersedes", out var sv)
                    || sv.ValueKind != JsonValueKind.Array) return false;
                return sv.EnumerateArray().Any(e => e.GetString() == q1);
            });
            var replayed = DecisionLog.ParseFromLines(lines282);
            okReplay = hasSupersedesKey
                && replayed.Count == 1
                && replayed[0].Question == q2
                && replayed[0].Supersedes.Contains(q1);
        }
        finally
        {
            try { Directory.Delete(dir282, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
        Console.WriteLine($"  会话行带 supersedes 且回放生效: {(okReplay ? "OK" : "FAIL")}");

        // ⑤ 从旧摘要补回时也要执行取代（MergeFromSummary 只补实例里没有的条目）
        var log3 = new DecisionLog();
        log3.Record(q1, "只统一命名，不碰契约");
        // 摘要的真实形态是两块都传：有效条目 + 「已作废」小节（见 AgentService.Context.cs 的调用）。
        var summary3 = DecisionLog.FormatBlock(
            [new DecisionLog.Decision(q2, "全量替换响应契约") { Supersedes = [q1] }],
            [new DecisionLog.Decision(q1, "只统一命名，不碰契约")]);
        log3.MergeFromSummary(summary3);
        var okMerge = log3.Count == 1 && log3.Items[0].Question == q2 && log3.Superseded.Count == 1;
        Console.WriteLine($"  从摘要补回时执行取代: {(okMerge ? "OK" : "FAIL")}");

        // ⑥ 作废列表有上限：无限取代不能把摘要撑爆
        var log4 = new DecisionLog();
        for (var i = 0; i < DecisionLog.MaxSuperseded + 3; i++)
        {
            log4.Record($"旧问题 {i}", $"旧答案 {i}");
            log4.Record($"新问题 {i}", $"新答案 {i}", [$"旧问题 {i}"]);
        }
        var okCap = log4.Superseded.Count <= DecisionLog.MaxSuperseded;
        Console.WriteLine($"  作废列表不超过 {DecisionLog.MaxSuperseded} 条: {(okCap ? "OK" : "FAIL")}");

        var ok282 = okFirst && okSuperseded && okBlock && okDefensive && okReplay && okMerge && okCap;
        Console.WriteLine($"  【测试 3.282】{(ok282 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.283 批量替换默认跳过日志/临时文件 + 构建告警折叠
    //       来源：会话 20261120-144004。一次文案统一把 .claude/hooks/pre-edit.log
    //       重写了 562 次、pre-write.log 234 次；33 次 run_build 里 15 次正文七成是警告，
    //       却只有 3 种签名（CS1573 同文件重复 10 次、每次约 600 字符）。
    // -----------------------------------------------------------------
    static void TestReplaceSkipsArtifacts283()
    {
        Console.WriteLine("【测试 3.283】批量替换跳过日志/临时文件；构建告警折叠重复项");

        // ① 分类（纯函数）
        var okClassify = FileSystemPlugin.IsNonSourceArtifact(".claude/hooks/pre-edit.log", "*", false)
            && FileSystemPlugin.IsNonSourceArtifact("a/pre-write.log", "*", false)
            && FileSystemPlugin.IsNonSourceArtifact("app.log.1", "*", false)
            && FileSystemPlugin.IsNonSourceArtifact("app.log.20260101", "*", false)
            && FileSystemPlugin.IsNonSourceArtifact("x.tmp", "*", false)
            && FileSystemPlugin.IsNonSourceArtifact("y.bak", "*", false)
            && !FileSystemPlugin.IsNonSourceArtifact("src/main.cs", "*", false)
            && !FileSystemPlugin.IsNonSourceArtifact("readme.md", "*", false)
            && !FileSystemPlugin.IsNonSourceArtifact("a.logger.cs", "*", false)
            // glob 点名扩展名 → 用户明确要改
            && !FileSystemPlugin.IsNonSourceArtifact("pre-edit.log", "*.log", false)
            && !FileSystemPlugin.IsNonSourceArtifact("x.tmp", "src/*.tmp", false)
            // path 直接指向单文件 → 已明确目标
            && !FileSystemPlugin.IsNonSourceArtifact("pre-edit.log", "pre-edit.log", true);
        Console.WriteLine($"  日志/临时文件分类: {(okClassify ? "OK" : "FAIL")}");

        // ② 真扫一遍：源码文件被改，日志文件被跳过并点名；glob/path 点名时能改
        var root283 = Path.Combine(Path.GetTempPath(), "skagent-e2e-283-" + Guid.NewGuid().ToString("N")[..8]);
        var okScan = false;
        var okGlob = false;
        var okExplicit = false;
        var okNoHit = false;
        try
        {
            void Write283(string rel, string text)
            {
                var full = Path.Combine(root283, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }

            Write283("src/a.cs", "var name = \"Acme\";\n");
            Write283("src/note.log", "Acme wrote to log\n");
            Write283("pre-write.log", "Acme log\n");

            var fs283 = new FileSystemPlugin(root283, approveChanges: false);

            var preview283 = fs283.ReplaceInFiles("Acme", "Globex");
            okScan = preview283.Contains("- src/a.cs: 1 处", StringComparison.Ordinal)
                && !preview283.Contains("- src/note.log", StringComparison.Ordinal)
                && !preview283.Contains("- pre-write.log", StringComparison.Ordinal)
                && preview283.Contains("已跳过 2 个日志/临时文件", StringComparison.Ordinal)
                && preview283.Contains("glob=\"*.log\"", StringComparison.Ordinal);

            var glob283 = fs283.ReplaceInFiles("Acme", "Globex", glob: "*.log");
            okGlob = glob283.Contains("- src/note.log: 1 处", StringComparison.Ordinal)
                && glob283.Contains("- pre-write.log: 1 处", StringComparison.Ordinal);

            var one283 = fs283.ReplaceInFiles("Acme", "Globex", path: "pre-write.log", dryRun: false);
            okExplicit = one283.Contains("已修改 1 个文件", StringComparison.Ordinal)
                && File.ReadAllText(Path.Combine(root283, "pre-write.log")).Contains("Globex", StringComparison.Ordinal);

            // 只在日志里有 → 未找到匹配时也要说明「跳过了哪些」
            var onlyLog283 = fs283.ReplaceInFiles("wrote", "written");
            okNoHit = onlyLog283.Contains("未找到匹配", StringComparison.Ordinal)
                && onlyLog283.Contains("已跳过", StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(root283, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
        Console.WriteLine($"  批量替换跳过日志并点名: {(okScan ? "OK" : "FAIL")}");
        Console.WriteLine($"  glob 点名扩展名时照常处理: {(okGlob ? "OK" : "FAIL")}");
        Console.WriteLine($"  path 指向单个日志文件时照常处理: {(okExplicit ? "OK" : "FAIL")}");
        Console.WriteLine($"  仅日志命中时说明跳过范围: {(okNoHit ? "OK" : "FAIL")}");

        // ③ 告警折叠：同文件同代码合成一条并计数；无代码的不合并
        var w = new List<BuildPlugin.Diagnostic>
        {
            new("warning", "CS1573", "Parameter has no matching param tag", "src/a.cs", 10, 5),
            new("warning", "CS1573", "Parameter has no matching param tag", "src/a.cs", 12, 5),
            new("warning", "CS1573", "Parameter has no matching param tag", "src/a.cs", 20, 5),
            new("warning", "CS8618", "Non-nullable field", "src/a.cs", 30, 5),
            new("warning", "", "某个没有代码的提示", "src/b.cs", 3, 1),
            new("warning", "", "另一个没有代码的提示", "src/b.cs", 4, 1),
        };
        var folded = BuildPlugin.FoldRepeatedWarnings(w);
        var okFold = folded.Count == 4
            && folded[0].Count == 3
            && folded[1].Count == 1
            && folded[2].Count == 1 && folded[3].Count == 1;
        Console.WriteLine($"  同文件同代码告警折叠: {(okFold ? "OK" : "FAIL")}");

        // ④ 单条消息超长时截断（否则一条泛型签名警告就吃掉整屏）
        var longMsg = new BuildPlugin.Diagnostic("warning", "CS1573", new string('x', 900), "a.cs", 1, 1);
        var rendered = BuildPlugin.FormatDiagnosticLine(longMsg, "a.cs");
        var okTruncate = rendered.Length < 400 && rendered.EndsWith("…", StringComparison.Ordinal);
        Console.WriteLine($"  超长诊断消息截断: {(okTruncate ? "OK" : "FAIL")}");

        var ok283 = okClassify && okScan && okGlob && okExplicit && okNoHit && okFold && okTruncate;
        Console.WriteLine($"  【测试 3.283】{(ok283 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.284 项目技能目录是「坐标」而非启动快照
    //       来源：会话 20261120-144004 从空目录起步，15:23 才把 24 个技能文档复制进来，
    //       之后整个会话 list_skills / read_skill 都看不见它们，用户连说三次「看项目的 .claude」。
    // -----------------------------------------------------------------
    static void TestSkillRootLazy284()
    {
        Console.WriteLine("【测试 3.284】项目技能目录中途出现也能被发现（技能根是坐标，签名按元数据判定）");

        var root284 = Path.Combine(Path.GetTempPath(), "skagent-e2e-284-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var skillsDir = Path.Combine(root284, ".claude", "skills");

            // ① 目录还不存在时签名是空串（表示「现在一个技能也没有」），而不是抛异常
            var before = AgentService.SkillSignatureOf(root284);
            var okBefore = before.Length == 0;

            // ② 中途建目录 + 建一个技能 → 签名必须变（否则系统提示里的清单永远不会重建）
            Directory.CreateDirectory(skillsDir);
            File.WriteAllText(Path.Combine(skillsDir, "demo.md"),
                "---\nname: demo\ndescription: 演示\n---\n\n# demo\n");
            var afterCreate = AgentService.SkillSignatureOf(root284);
            var okCreate = afterCreate.Length > 0 && afterCreate != before;

            // ③ 内容不变时签名稳定（每轮都变会把系统提示前缀缓存打掉）
            var again = AgentService.SkillSignatureOf(root284);
            var okStable = again == afterCreate;

            // ④ 新增一个技能 → 变；改名/改内容（文件数不变但 mtime 变）→ 也要变
            File.WriteAllText(Path.Combine(skillsDir, "other.md"),
                "---\nname: other\ndescription: 另一个\n---\n\n# other\n");
            var afterAdd = AgentService.SkillSignatureOf(root284);
            var okAdd = afterAdd != afterCreate;

            var demoPath = Path.Combine(skillsDir, "demo.md");
            File.SetLastWriteTimeUtc(demoPath, DateTime.UtcNow.AddMinutes(5));
            var afterTouch = AgentService.SkillSignatureOf(root284);
            var okTouch = afterTouch != afterAdd;

            // ⑤ 技能插件的列举/查找本身现查（坐标语义）：目录后建也能列出来。
            //    插件自己的技能根与项目根必须是两个不同目录，否则 SetProjectExtraRoots 会按「同名根」跳过。
            var plugin = new SkillRegistryPlugin(Path.Combine(root284, "agent-skills"), root284);
            plugin.SetProjectExtraRoots([skillsDir]);
            var listed = plugin.ListSkills();
            var okListed = listed.Contains("demo", StringComparison.Ordinal)
                && listed.Contains("other", StringComparison.Ordinal);

            var ok284 = okBefore && okCreate && okStable && okAdd && okTouch && okListed;
            Console.WriteLine($"  目录不存在时签名为空: {(okBefore ? "OK" : "FAIL")}");
            Console.WriteLine($"  中途新建目录/技能后签名变化: {(okCreate ? "OK" : "FAIL")}");
            Console.WriteLine($"  无变化时签名稳定: {(okStable ? "OK" : "FAIL")}");
            Console.WriteLine($"  新增技能/改动内容都能被识别: {(okAdd && okTouch ? "OK" : "FAIL")}");
            Console.WriteLine($"  技能列举现查目录: {(okListed ? "OK" : "FAIL")}");
            Console.WriteLine($"  【测试 3.284】{(ok284 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root284, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.285 show_intent 的确认候选：后三项是同一件事，只读侦察此前是空话
    //       旧候选：按计划做 / 只读侦察 / 计划要改 / 先别动 / 沟通讨论。
    //       「计划要改」「先别动」「沟通讨论」三条处置逐字相同（同一个 Discuss 叫停、
    //       同一句终端提示、同一段 SkipResult），而本轮在叫停后不会再发模型请求，
    //       那几句**不同**的回执根本没人读；「只读侦察」则只回一句提示，程序侧什么都不管，
    //       侦察预算仍按「要改文件」推进，读满 16 / 24 步就催模型落盘，把用户的要求推翻。
    // -----------------------------------------------------------------
    static void TestPlanChoice285()
    {
        Console.WriteLine("【测试 3.285】show_intent 候选合并 + 只读侦察落到程序侧");

        // ① 候选表：通用框 3 项、执行者框 3 项，两者都不再追加「沟通讨论」（3 号就是讨论本身）
        var okPlanOptions = IntentionPlugin.PlanOptions.Count == 3
            && IntentionPlugin.PlanOptions[0] == "按这个计划做"
            && IntentionPlugin.PlanOptions[IntentionPlugin.ReadOnlyChoiceIndex].Contains("只读侦察", StringComparison.Ordinal)
            && IntentionPlugin.PlanOptions[IntentionPlugin.StopChoiceIndex].Contains("先别动", StringComparison.Ordinal)
            // 旧的三项重复候选必须消失
            && IntentionPlugin.PlanOptions.All(o => !o.Contains("计划要改", StringComparison.Ordinal))
            // 「先别动」已经是讨论，候选表里不能再有一个同义的「沟通讨论」
            && IntentionPlugin.PlanOptions.All(o => !o.Contains(ChoiceResult.DiscussLabel, StringComparison.Ordinal));
        var okExecutorOptions = IntentionPlugin.ExecutorOptions.Count == 3
            && IntentionPlugin.ExecutorOptions[2].Contains("先别动", StringComparison.Ordinal);

        // ② 三条「停下」路径必须产出**完全相同**的用户可见结果——这正是合并成一项的依据
        var stopA = new TurnStopSignal();
        var stopB = new TurnStopSignal();
        var stopC = new TurnStopSignal();
        stopA.Discuss("修订计划");
        stopB.Discuss("讨论计划");
        stopC.Discuss("确认执行计划");
        static string Strip285(string line) => line
            .Replace("（修订计划）", "").Replace("（讨论计划）", "").Replace("（确认执行计划）", "");
        var sameConsole = Strip285(stopA.ConsoleLine) == Strip285(stopB.ConsoleLine)
            && Strip285(stopB.ConsoleLine) == Strip285(stopC.ConsoleLine);
        var okSameStop = sameConsole && stopA.SkipResult == stopB.SkipResult && stopB.SkipResult == stopC.SkipResult;

        // ③ 选「只读侦察」：程序侧置位本轮只读，写类工具被拦，读类工具照常
        var policy = new ToolPolicy();
        var log = new DecisionLog();
        var plugin = new IntentionPlugin(log, new TurnStopSignal()) { Policy = policy };
        var ret = plugin.ApplyPlanChoice(
            ChoiceResult.Ok([IntentionPlugin.ReadOnlyChoiceIndex]), "看下这个报错", "1.读日志 2.定位",
            null, null, null);
        var writeDenied = !policy.IsAllowed("write_file", out var writeDenial);
        var editDenied = !policy.IsAllowed("FileSystem.edit_file", out _);
        var runDenied = !policy.IsAllowed("run_command", out _);
        var readAllowed = policy.IsAllowed("read_file", out _) && policy.IsAllowed("grep", out _);
        var okReadOnly = policy.TurnReadOnly && writeDenied && editDenied && runDenied && readAllowed
            && writeDenial.Contains("只读侦察", StringComparison.Ordinal)
            && ret.Contains("只读侦察", StringComparison.Ordinal)
            // 只读侦察不是「批准」：不能记进决策簿
            && log.CurrentPlan is null;

        // ④ /bypass 也拦（用户点的是这一轮的做法，不是权限策略的例外）；复位后放行
        policy.BypassPermissions = true;
        var okBypass = !policy.IsAllowed("write_file", out _) && policy.IsRestricted;
        policy.ResetTurnReadOnly();
        var okReset = policy.IsAllowed("write_file", out _) && !policy.IsRestricted && !policy.TurnReadOnly;

        // ⑤ 其余三项的落点：批准 → 记计划；先别动 → 叫停；取消 → 叫停(取消)
        var logApprove = new DecisionLog();
        var approveStop = new TurnStopSignal();
        new IntentionPlugin(logApprove, approveStop).ApplyPlanChoice(
            ChoiceResult.Ok([0]), "加个入口", "1.改列表", null, null, null);
        var okApprove = logApprove.CurrentPlan is not null && !approveStop.IsRequested;

        var stopSignal = new TurnStopSignal();
        var stopRet = new IntentionPlugin(new DecisionLog(), stopSignal).ApplyPlanChoice(
            ChoiceResult.Ok([IntentionPlugin.StopChoiceIndex]), "加个入口", "1.改列表", null, null, null);
        var okStop = stopSignal.Outcome == TurnStopSignal.DiscussOutcome
            && stopRet.Contains("先别动", StringComparison.Ordinal);

        var cancelSignal = new TurnStopSignal();
        new IntentionPlugin(new DecisionLog(), cancelSignal).ApplyPlanChoice(
            ChoiceResult.Cancel(), "加个入口", "1.改列表", null, null, null);
        var okCancel = cancelSignal.Outcome == TurnStopSignal.CancelledOutcome;

        var discussSignal = new TurnStopSignal();
        new IntentionPlugin(new DecisionLog(), discussSignal).ApplyPlanChoice(
            ChoiceResult.Discuss(), "加个入口", "1.改列表", null, null, null);
        var okDiscuss = discussSignal.Outcome == TurnStopSignal.DiscussOutcome;

        // ⑥ 没有策略实例（E2E / 子代理）时不抛异常，仍返回提示
        var bareRet = new IntentionPlugin().ApplyPlanChoice(
            ChoiceResult.Ok([IntentionPlugin.ReadOnlyChoiceIndex]), "看下", "1.读", null, null, null);
        var okBare = bareRet.Contains("只读侦察", StringComparison.Ordinal);

        var ok285 = okPlanOptions && okExecutorOptions && okSameStop && okReadOnly && okBypass && okReset
            && okApprove && okStop && okCancel && okDiscuss && okBare;
        Console.WriteLine($"  候选表合并（通用 3 项 / 执行者 3 项不追加讨论）: {(okPlanOptions && okExecutorOptions ? "OK" : "FAIL")}");
        Console.WriteLine($"  三条停下路径用户可见结果一致: {(okSameStop ? "OK" : "FAIL")}");
        Console.WriteLine($"  只读侦察 → 程序侧拦截写类工具: {(okReadOnly ? "OK" : "FAIL")}");
        Console.WriteLine($"  /bypass 仍拦本轮只读，复位后放行: {(okBypass && okReset ? "OK" : "FAIL")}");
        Console.WriteLine($"  批准/先别动/取消/沟通讨论各自落点: {(okApprove && okStop && okCancel && okDiscuss ? "OK" : "FAIL")}");
        Console.WriteLine($"  无策略实例时降级为提示: {(okBare ? "OK" : "FAIL")}");
        Console.WriteLine($"  【测试 3.285】{(ok285 ? "全部 OK" : "存在失败项")}\n");
    }

}
