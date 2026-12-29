using System.Text;
using System.Text.Json;
using SKAgent.Core;
using SKAgent.Plugins;

// -----------------------------------------------------------------
// 离线用例：测试 3.404 – 3.410（会话 20261226-151148 / 20261224-114818 复盘后的改进）：
//   3.404 glob/grep 的 pattern 相对 path 目录匹配、pattern 首段目录收窄扫描起点、
//         零结果 note 只点名本次真实剪掉的目录类别 + 说明匹配基准；
//   3.405 ParseDiagnostics 支持 dotnet format 的无数字错误码（error WHITESPACE:），
//         且 `中文提示: error ABC123:` / `Error: something happened` 等噪声仍被排除；
//   3.406 /init 的 BuildProbe 读取清单关键字段（csproj / package.json / go.mod / pyproject / README），
//         坏清单 / 非文本不抛异常；
//   3.407 TodoPlugin 同一步批量合并广播（BeginBatch/EndBatch：多次写入只触发一次 OnChanged 且是最终态，
//         直接调用仍逐次触发，无改动不触发）；
//   3.408 会话记录 finish_reason 与截断告警落盘（assistant/attempt.finishReason + role:notice）；
//   3.409 交付验证闸门（DeliveryVerification：没验证过 / 验证后又改 / 修 bug 没跑测试 / 清单陈旧）；
//   3.410 中断落盘（turn/end interrupted:true 仍算未完成 + IsTestVerification + 清单未完成计数 +
//         NudgeGate delivery_verify 可关）；
//   （3.411 起见 Part23.cs）
// -----------------------------------------------------------------
partial class Program
{
    static void Part22(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        _ = cmdArgs; _ = onlyChat; _ = skillsDir;
        if (!onlyPlugin && onlyChat) return;   // 只有对话模式时不跑

        TestGlobPathSemantics404();
        TestFormatDiagnostics405();
        TestInitManifestProbe406();
        TestTodoBatchNotify407();
        TestFinishReasonAndNotice408();
        TestDeliveryVerificationGate409();
        TestInterruptedTurnAndGates410();
    }

    // -----------------------------------------------------------------
    // 3.404 glob/grep pattern 相对 path 匹配 + 收窄扫描起点 + 零结果说明按实际剪枝
    // -----------------------------------------------------------------
    static void TestGlobPathSemantics404()
    {
        Console.WriteLine("【测试 3.404】glob pattern 相对 path 匹配 / 首段目录收窄 / 零结果说明只点名真实剪枝");

        var dir404 = Path.Combine(Path.GetTempPath(), "skagent-e2e-404-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            void Write404(string rel, string text)
            {
                var full = Path.Combine(dir404, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text, new UTF8Encoding(false));
            }

            Write404("AsdaE3Rs485Tool/bin/Debug/AsdaE3Rs485Tool.exe", "MZ-exe-404");
            Write404("AsdaE3Rs485Tool/Program.cs", "class Program { }\n");
            Write404("AsdaE3Rs485Tool/Docs/readme.txt", "hello404\n");
            Write404("src/App.cs", "class App { }\n");
            Write404("pkg.node_modules/pkg/file.json", "{}");   // 形态相似但不是依赖目录名
            Write404("node_modules/pkg/x.json", "{}");
            var fs404 = new FileSystemPlugin(dir404, approveChanges: false);

            // ① 模型实际写法（会话 20261226-151148 T4）：path=项目目录、pattern 相对该目录
            var g1a = fs404.Glob("bin/**/AsdaE3Rs485Tool.exe", path: "AsdaE3Rs485Tool");
            var g1b = fs404.Glob("**/bin/**/*.exe", path: "AsdaE3Rs485Tool");
            var okRel404 = g1a.Contains("\"count\": 1")
                && g1a.Contains("AsdaE3Rs485Tool/bin/Debug/AsdaE3Rs485Tool.exe")
                && g1b.Contains("AsdaE3Rs485Tool/bin/Debug/AsdaE3Rs485Tool.exe")
                && !g1b.Contains("Program.cs");
            Console.WriteLine($"  path 目录下 pattern 相对该目录匹配: {(okRel404 ? "OK" : "FAIL")}");
            if (!okRel404) Console.WriteLine($"    g1a={g1a.ReplaceLineEndings(" | ")}\n    g1b={g1b.ReplaceLineEndings(" | ")}");

            // ② 向后兼容：相对基础目录的旧写法照旧命中（3.256 / 3.394 既有断言不变）
            var g2 = fs404.Glob("AsdaE3Rs485Tool/bin/**/*.exe");
            var okLegacy404 = g2.Contains("AsdaE3Rs485Tool/bin/Debug/AsdaE3Rs485Tool.exe");
            Console.WriteLine($"  基础目录相对写法不变: {(okLegacy404 ? "OK" : "FAIL")}");

            // ③ pattern 首段是字面目录名：扫描起点收窄到该子目录（T1 在 ~/.nuget/packages 上白扫 2 万条目的根因）
            var narrow = FileSystemPlugin.NarrowGlobRoot(dir404, "AsdaE3Rs485Tool/**/*.exe");
            var okNarrow = narrow == Path.Combine(dir404, "AsdaE3Rs485Tool")
                && FileSystemPlugin.NarrowGlobRoot(dir404, "**/*.exe") == dir404
                && FileSystemPlugin.NarrowGlobRoot(dir404, "no-such-dir/**/*.exe") == dir404
                && FileSystemPlugin.NarrowGlobRoot(dir404, "*.exe") == dir404
                && FileSystemPlugin.NarrowGlobRoot(dir404, ".git/**") == dir404;   // 不可忽略目录不被收窄绕过
            Console.WriteLine($"  首段字面目录收窄扫描起点: {(okNarrow ? "OK" : "FAIL")}");
            if (!okNarrow) Console.WriteLine($"    narrow={narrow}");

            // ④ 零结果且 pattern 含 /：说明匹配基准（两种都试过 + 相对 path 的写法提示）
            var g4a = fs404.Glob("NoSuch/**/*.exe", path: "src");
            var okHint404 = g4a.Contains("\"count\": 0")
                && g4a.Contains("pattern 含 /")
                && g4a.Contains("相对 path（src）")
                && g4a.Contains("**/文件名");
            var g4b = fs404.Glob("NoSuch/**/*.exe");
            var okHintRoot404 = g4b.Contains("\"count\": 0")
                && g4b.Contains("相对基础目录")
                && !g4b.Contains("相对 path（");   // 没传 path 就不提「相对 path」
            Console.WriteLine($"  零结果说明含匹配基准: {(okHint404 && okHintRoot404 ? "OK" : "FAIL")}");
            if (!(okHint404 && okHintRoot404))
                Console.WriteLine($"    g4a={g4a.ReplaceLineEndings(" | ")}\n    g4b={g4b.ReplaceLineEndings(" | ")}");

            // ⑤ 零结果说明只点名**真实遇到并剪掉**的类别：
            //    path=src 下只有 src/App.cs（没剪任何依赖/产物目录）→ note 不提 includeDependencies 也不提构建产物
            var g5 = fs404.Glob("**/*.nope", path: "src");
            var okNoFalsePrune404 = g5.Contains("\"count\": 0")
                && !g5.Contains("includeDependencies")
                && !g5.Contains("构建产物")
                && !g5.Contains("依赖目录");
            //    根目录确实有 node_modules → 点名依赖目录；没有 bin/obj/dist 被剪到（只在 AsdaE3Rs485Tool/bin 下，
            //    但根级扫描剪枝只在子目录展开时统计，所以这里仍要点名依赖目录、不点名构建产物）
            var g6 = fs404.Glob("**/*.nope");
            var okOnlyRealPrune404 = g6.Contains("node_modules") && g6.Contains("依赖目录")
                && g6.Contains("includeDependencies");
            Console.WriteLine($"  零结果只点名真实剪掉的目录: {(okNoFalsePrune404 && okOnlyRealPrune404 ? "OK" : "FAIL")}");
            if (!(okNoFalsePrune404 && okOnlyRealPrune404))
                Console.WriteLine($"    g5={g5.ReplaceLineEndings(" | ")}\n    g6={g6.ReplaceLineEndings(" | ")}");

            // ⑥ 纯函数：GlobNoMatchNote 各分支
            var fnBoth404 = FileSystemPlugin.GlobNoMatchNote("*.x", null, true, true, true, true);
            var okFn404 = FileSystemPlugin.GlobNoMatchNote("*.x", null, false, false, false, false) == ""
                && fnBoth404.Contains("依赖目录") && fnBoth404.Contains("includeDependencies")
                && fnBoth404.Contains("构建产物") && fnBoth404.Contains("**/bin/**/*.exe")
                && !fnBoth404.Contains("pattern 含 /")                 // pattern 不含 / 时不加匹配基准句
                && FileSystemPlugin.GlobNoMatchNote("a/b/*.x", null, true, false, false, false).Contains("相对基础目录")
                && !FileSystemPlugin.GlobNoMatchNote("a/b/*.x", null, true, false, false, false).Contains("依赖目录")
                && FileSystemPlugin.GlobNoMatchNote("a/b/*.x", "sub", true, false, true, false)
                    .Contains("相对 path（sub）")
                && FileSystemPlugin.GlobNoMatchNote("a/b/*.x", null, true, true, true, true, complete: false)
                    .StartsWith("本次跳过了");
            Console.WriteLine($"  GlobNoMatchNote 分支: {(okFn404 ? "OK" : "FAIL")}");

            // ⑦ 同类修复：grep / replace_in_files 的 glob 也认相对 path 目录的写法
            var gr7 = fs404.Grep("hello404", path: "AsdaE3Rs485Tool", glob: "Docs/*.txt");
            var gr7b = fs404.Grep("hello404", path: "AsdaE3Rs485Tool", glob: "**/Docs/*.txt");
            var rp7 = fs404.ReplaceInFiles("hello404", "bye404", path: "AsdaE3Rs485Tool", glob: "Docs/*.txt");
            var okSameKind404 = gr7.Contains("AsdaE3Rs485Tool/Docs/readme.txt")
                && gr7b.Contains("AsdaE3Rs485Tool/Docs/readme.txt")
                && rp7.Contains("[预览]") && rp7.Contains("AsdaE3Rs485Tool/Docs/readme.txt");
            Console.WriteLine($"  grep / replace 的 glob 相对 path 匹配: {(okSameKind404 ? "OK" : "FAIL")}");
            if (!okSameKind404)
                Console.WriteLine($"    gr7={gr7.ReplaceLineEndings(" | ")}\n    gr7b={gr7b.ReplaceLineEndings(" | ")}\n    rp7={rp7.ReplaceLineEndings(" | ")}");

            // ⑧ grep 零结果说明同样只点名真实剪掉的目录（path 省略时）：
            //    根树里既有 node_modules 也有 AsdaE3Rs485Tool/bin → 两类都点名；
            //    以 src 为根（没有依赖/产物目录）→ 一类都不提
            var gr8a = fs404.Grep("ZZZ_no_such_404");
            var okGrepBoth404 = gr8a.StartsWith("未找到匹配") && gr8a.Contains("依赖目录")
                && gr8a.Contains("构建产物");
            var fsSrc404 = new FileSystemPlugin(Path.Combine(dir404, "src"), approveChanges: false);
            var gr8bSrc = fsSrc404.Grep("ZZZ_no_such_404");
            var okGrepNone404 = gr8bSrc.StartsWith("未找到匹配") && !gr8bSrc.Contains("依赖目录")
                && !gr8bSrc.Contains("构建产物");
            var okGrepNoFalse404 = okGrepBoth404 && okGrepNone404;
            Console.WriteLine($"  grep 零结果说明只点名真实剪枝: {(okGrepNoFalse404 ? "OK" : "FAIL")}");
            if (!okGrepNoFalse404)
                Console.WriteLine($"    gr8a={gr8a.ReplaceLineEndings(" | ")}\n    gr8bSrc={gr8bSrc.ReplaceLineEndings(" | ")}");

            var ok404 = okRel404 && okLegacy404 && okNarrow && okHint404 && okHintRoot404
                && okNoFalsePrune404 && okOnlyRealPrune404 && okFn404 && okSameKind404 && okGrepNoFalse404;
            Console.WriteLine($"  【测试 3.404】{(ok404 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir404, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.405 ParseDiagnostics：dotnet format 的无数字错误码
    // -----------------------------------------------------------------
    static void TestFormatDiagnostics405()
    {
        Console.WriteLine("【测试 3.405】ParseDiagnostics 支持 dotnet format 无数字错误码（WHITESPACE 等）");

        // 会话 20261226-151148 实况：run_lint 输出 dotnet format 诊断，旧正则要求 code 含数字 → 一条都不认
        const string format405 =
            "E:\\wwwroot\\2026\\1226Test\\AsdaE3Rs485Tool\\AsdaE3.cs(206,72): error WHITESPACE: 修复空格格式。 删除 1 字符。 [E:\\wwwroot\\2026\\1226Test\\AsdaE3Rs485Tool\\AsdaE3Rs485Tool.csproj]\n"
            + "E:\\wwwroot\\2026\\1226Test\\AsdaE3Rs485Tool\\AsdaE3.cs(12,1): warning IDE0005: Using directive is unnecessary. [E:\\wwwroot\\2026\\1226Test\\AsdaE3Rs485Tool\\AsdaE3Rs485Tool.csproj]\n";
        var d405 = BuildPlugin.ParseDiagnostics(format405);
        var err405 = d405.FirstOrDefault(d => d.Severity == "error");
        var warn405 = d405.FirstOrDefault(d => d.Severity == "warning");
        var okFormat405 = d405.Count == 2
            && err405 is { Code: "WHITESPACE", Line: 206, Column: 72 }
            && err405.File.EndsWith("AsdaE3.cs", StringComparison.Ordinal)
            && err405.Message.Contains("修复空格格式", StringComparison.Ordinal)
            && !err405.Message.Contains("csproj", StringComparison.Ordinal)
            && warn405 is { Code: "IDE0005", Line: 12, Column: 1 };
        Console.WriteLine($"  dotnet format 诊断解析（WHITESPACE / IDE0005）: {(okFormat405 ? "OK" : "FAIL")}");
        if (!okFormat405)
            Console.WriteLine($"    diags: {string.Join(" | ", d405.Select(d => $"{d.Severity}:{d.Code}:{d.Message}:{d.File}:{d.Line},{d.Column}"))}");

        // 渲染不再走「未能解析出诊断」
        var render405 = BuildPlugin.RenderDiagnostics(format405, preferErrors: true);
        var okRender405 = render405.Contains("错误 1 个、警告 1 个", StringComparison.Ordinal)
            && render405.Contains("WHITESPACE", StringComparison.Ordinal)
            && !render405.Contains("未能解析出诊断", StringComparison.Ordinal);
        Console.WriteLine($"  渲染给出条目而非「未能解析出诊断」: {(okRender405 ? "OK" : "FAIL")}");
        if (!okRender405) Console.WriteLine($"    render={render405.ReplaceLineEndings(" | ")}");

        // 无位置形式（RxBareDiag）的无数字代码也认
        var bare405 = BuildPlugin.ParseDiagnostics("A.cs : error WHITESPACE: 修复空格格式。\nerror IDE0005: 移除无用 using");
        var okBare405 = bare405.Count == 2
            && bare405[0] is { Code: "WHITESPACE", Severity: "error" } && bare405[0].File.EndsWith("A.cs", StringComparison.Ordinal)
            && bare405[1] is { Code: "IDE0005", Line: 0 } && bare405[1].File == "";
        Console.WriteLine($"  无位置形态的无数字代码: {(okBare405 ? "OK" : "FAIL")}");
        if (!okBare405)
            Console.WriteLine($"    diags: {string.Join(" | ", bare405.Select(d => $"{d.Severity}:{d.Code}:{d.File}:{d.Line}"))}");

        // 回归：假诊断仍被排除（3.87 / 3.379 的噪声行）
        var noise405 = BuildPlugin.ParseDiagnostics(
            "中文提示: error ABC123: 不该被当成诊断\nError: something happened\n提示: warning ABC: 中文警告\n");
        var okNoise405 = noise405.Count == 0;
        Console.WriteLine($"  噪声行（中文提示/Error:）仍排除: {(okNoise405 ? "OK" : "FAIL")}");
        if (!okNoise405)
            Console.WriteLine($"    diags: {string.Join(" | ", noise405.Select(d => $"{d.Severity}:{d.Code}:{d.Message}:{d.File}"))}");

        // 回归：vuedx 纯数字代码的横杠式照常解析
        var dash405 = BuildPlugin.ParseDiagnostics("src/a.ts:3:4 - error 2741: missing prop\nsrc/a.ts:5:6 - error WHITESPACE: format");
        var okDash405 = dash405.Count == 2
            && dash405[0] is { Code: "2741", Line: 3 }
            && dash405[1] is { Code: "WHITESPACE", Line: 5 };
        Console.WriteLine($"  横杠式：纯数字与字母代码都认: {(okDash405 ? "OK" : "FAIL")}");
        if (!okDash405)
            Console.WriteLine($"    diags: {string.Join(" | ", dash405.Select(d => $"{d.Severity}:{d.Code}:{d.Line}"))}");

        var ok405 = okFormat405 && okRender405 && okBare405 && okNoise405 && okDash405;
        Console.WriteLine($"  【测试 3.405】{(ok405 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.406 /init 的 BuildProbe 读清单关键字段
    // -----------------------------------------------------------------
    static void TestInitManifestProbe406()
    {
        Console.WriteLine("【测试 3.406】/init BuildProbe 清单要点（csproj / package.json / go.mod / pyproject / README）");

        var dir406 = Path.Combine(Path.GetTempPath(), "skagent-e2e-406-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir406);
        try
        {
            void Write406(string rel, string text)
            {
                var full = Path.Combine(dir406, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text, new UTF8Encoding(false));
            }

            Write406("App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>WinExe</OutputType>
                    <TargetFramework>net10.0-windows</TargetFramework>
                    <UseWindowsForms>true</UseWindowsForms>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                    <PackageReference Include="System.IO.Ports" Version="8.0.0" />
                  </ItemGroup>
                </Project>
                """);
            Write406("web/package.json", """
                { "name": "demo-web", "scripts": { "dev": "vite", "build": "vite build", "test": "vitest run" },
                  "dependencies": { "vue": "^3.4.0" }, "devDependencies": { "vite": "^5.0.0" } }
                """);
            Write406("go.mod", """
                module github.com/acme/demo

                go 1.22

                require (
                	github.com/gin-gonic/gin v1.9.1
                	golang.org/x/sys v0.18.0
                )
                """);
            Write406("pyproject.toml", """
                [project]
                name = "demo-py"
                requires-python = ">=3.11"
                dependencies = [
                  "requests==2.31.0",
                  "pydantic>=2.0",
                ]
                """);
            Write406("README.md", "# Demo Project\n\nA tiny RS-485 toolkit.\n");
            Write406("broken/package.json", "{ not valid json");
            Write406("bin/blob.bin", "\u0000\u0001\u0002");

            var probe406 = ProjectInitializer.BuildProbe(dir406, maxEntries: 200, maxDepth: 4);
            var okSection406 = probe406.Contains("【清单要点】", StringComparison.Ordinal);
            var okCsproj406 = probe406.Contains("Sdk=Microsoft.NET.Sdk", StringComparison.Ordinal)
                && probe406.Contains("TargetFramework=net10.0-windows", StringComparison.Ordinal)
                && probe406.Contains("OutputType=WinExe", StringComparison.Ordinal)
                && probe406.Contains("UseWindowsForms=true", StringComparison.Ordinal)
                && probe406.Contains("Newtonsoft.Json 13.0.3", StringComparison.Ordinal)
                && probe406.Contains("System.IO.Ports 8.0.0", StringComparison.Ordinal);
            var okPkg406 = probe406.Contains("name=demo-web", StringComparison.Ordinal)
                && probe406.Contains("dev=vite", StringComparison.Ordinal)
                && probe406.Contains("test=vitest run", StringComparison.Ordinal)
                && probe406.Contains("dependencies=1 个", StringComparison.Ordinal);
            var okGo406 = probe406.Contains("module=github.com/acme/demo", StringComparison.Ordinal)
                && probe406.Contains("go=1.22", StringComparison.Ordinal)
                && probe406.Contains("github.com/gin-gonic/gin v1.9.1", StringComparison.Ordinal);
            var okPy406 = probe406.Contains("name=demo-py", StringComparison.Ordinal)
                && probe406.Contains("requires-python>=3.11", StringComparison.Ordinal)
                && probe406.Contains("requests==2.31.0", StringComparison.Ordinal);
            var okReadme406 = probe406.Contains("摘要: # Demo Project / A tiny RS-485 toolkit.", StringComparison.Ordinal);
            var okStillExcludes406 = !probe406.Contains("node_modules") && !probe406.Contains("blob.bin");
            Console.WriteLine($"  清单要点节存在: {okSection406}");
            Console.WriteLine($"  csproj 字段（SDK/TFM/OutputType/PackageReference）: {(okCsproj406 ? "OK" : "FAIL")}");
            Console.WriteLine($"  package.json scripts/deps: {(okPkg406 ? "OK" : "FAIL")}");
            Console.WriteLine($"  go.mod module/require: {(okGo406 ? "OK" : "FAIL")}");
            Console.WriteLine($"  pyproject name/python/deps: {(okPy406 ? "OK" : "FAIL")}");
            Console.WriteLine($"  README 摘要: {(okReadme406 ? "OK" : "FAIL")}");
            Console.WriteLine($"  仍跳过构建产物: {(okStillExcludes406 ? "OK" : "FAIL")}");
            if (!(okCsproj406 && okPkg406 && okGo406 && okPy406 && okReadme406))
                Console.WriteLine($"    probe=\n{probe406}");

            // 坏清单不抛异常；纯函数空列表返回空
            var okRobust406 = ProjectInitializer.ExtractManifestDetails(dir406, ["broken/package.json", "missing.csproj"])
                    .All(l => !l.Contains("not valid json", StringComparison.Ordinal))
                && ProjectInitializer.ExtractManifestDetails(dir406, []).Count == 0;
            Console.WriteLine($"  坏清单 / 空输入不抛异常: {(okRobust406 ? "OK" : "FAIL")}");

            var okPrompt406 = ProjectInitializer.GeneratorSystemPrompt.Contains("清单要点", StringComparison.Ordinal)
                && ProjectInitializer.GeneratorSystemPrompt.Contains("TargetFramework", StringComparison.Ordinal)
                && ProjectInitializer.GeneratorSystemPrompt.Contains("绝不编造", StringComparison.Ordinal);
            Console.WriteLine($"  生成提示引用清单要点: {(okPrompt406 ? "OK" : "FAIL")}");

            var ok406 = okSection406 && okCsproj406 && okPkg406 && okGo406 && okPy406 && okReadme406
                && okStillExcludes406 && okRobust406 && okPrompt406;
            Console.WriteLine($"  【测试 3.406】{(ok406 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir406, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.407 TodoPlugin 同一步批量合并广播
    // -----------------------------------------------------------------
    static void TestTodoBatchNotify407()
    {
        Console.WriteLine("【测试 3.407】TodoPlugin BeginBatch/EndBatch 批量合并广播");

        var todos407 = new TodoPlugin();
        var events407 = new List<IReadOnlyList<TodoPlugin.TodoItem>>();
        todos407.OnChanged = items => events407.Add(items.ToArray());

        todos407.TodoWrite("- [ ] 步骤一\n- [ ] 步骤二\n- [ ] 步骤三\n- [ ] 步骤四\n- [ ] 步骤五");
        var afterWrite407 = events407.Count;   // 直接调用：写入立即广播一次（3.125 / 3.252 语义不变）

        // 模拟同一次模型请求里串行执行 5 个 todo_mark（T1 S39 的实况）
        todos407.BeginBatch();
        for (var i = 1; i <= 5; i++)
            todos407.TodoMark(i.ToString(), "completed");
        var duringBatch407 = events407.Count;   // 批内一次都不广播
        todos407.EndBatch();
        var okBatch407 = afterWrite407 == 1
            && duringBatch407 == 1
            && events407.Count == 2
            && events407[^1].Count == 5
            && events407[^1].All(t => t.Status == "completed");
        Console.WriteLine($"  批内多次写入只广播一次且为最终态: {(okBatch407 ? "OK" : "FAIL")}");
        if (!okBatch407)
            Console.WriteLine($"    counts: afterWrite={afterWrite407} during={duringBatch407} total={events407.Count}");

        // 批内无写入（全是失败调用 / 只读清单）→ EndBatch 不触发
        var beforeEmpty407 = events407.Count;
        todos407.BeginBatch();
        todos407.TodoMark("9", "completed");    // 越界：不写清单
        todos407.TodoMark("1", "bad-status");   // 坏状态：不写清单
        todos407.EndBatch();
        var okNoop407 = events407.Count == beforeEmpty407;
        Console.WriteLine($"  批内无实际改动不触发广播: {(okNoop407 ? "OK" : "FAIL")}");

        // 嵌套 BeginBatch：只有最外层 EndBatch 触发一次
        var beforeNested407 = events407.Count;
        todos407.BeginBatch();
        todos407.BeginBatch();
        todos407.TodoMark("1", "pending");
        todos407.EndBatch();                    // 内层退出：仍是批内
        var afterInner407 = events407.Count;
        todos407.EndBatch();                    // 最外层退出：广播
        var okNested407 = afterInner407 == beforeNested407
            && events407.Count == beforeNested407 + 1
            && events407[^1][0].Status == "pending";
        Console.WriteLine($"  嵌套批量只在最外层结束广播: {(okNested407 ? "OK" : "FAIL")}");

        // 批量含 Clear：批末广播的是空清单
        var beforeClear407 = events407.Count;
        todos407.BeginBatch();
        todos407.TodoMark("2", "in_progress");
        todos407.Clear();
        todos407.EndBatch();
        var okClearBatch407 = events407.Count == beforeClear407 + 1 && events407[^1].Count == 0;
        Console.WriteLine($"  批量内 Clear 广播空清单: {(okClearBatch407 ? "OK" : "FAIL")}");

        // 直接调用（不在批内）仍逐次触发：与 3.252 的 4 次断言同口径
        var direct407 = new TodoPlugin();
        var directEvents407 = new List<int>();
        direct407.OnChanged = items => directEvents407.Add(items.Count);
        direct407.TodoWrite("- [ ] A\n- [ ] B");
        direct407.TodoMark("1", "in_progress");
        direct407.TodoMark("1", "completed");
        direct407.TodoWrite("- [ ] C");
        var okDirect407 = directEvents407.Count == 4
            && directEvents407[0] == 2 && directEvents407[^1] == 1;
        Console.WriteLine($"  非批量直接调用仍逐次触发: {(okDirect407 ? "OK" : "FAIL")}");

        // 多 OnChanged 委托 / 动态 replace：读回的是最新委托
        var swap407 = new TodoPlugin();
        var hitA = 0; var hitB = 0;
        swap407.OnChanged = _ => hitA++;
        swap407.OnChanged = _ => hitB++;
        swap407.BeginBatch();
        swap407.TodoWrite("- [ ] X");
        swap407.EndBatch();
        var okSwap407 = hitA == 0 && hitB == 1 && swap407.OnChanged is not null;
        Console.WriteLine($"  OnChanged 替换后批末调最新委托: {(okSwap407 ? "OK" : "FAIL")}");

        var ok407 = okBatch407 && okNoop407 && okNested407 && okClearBatch407 && okDirect407 && okSwap407;
        Console.WriteLine($"  【测试 3.407】{(ok407 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.408 会话记录 finish_reason 与截断告警落盘
    // -----------------------------------------------------------------
    static void TestFinishReasonAndNotice408()
    {
        Console.WriteLine("【测试 3.408】assistant/attempt 记 finishReason + notice 行落盘");

        var dir408 = Path.Combine(Path.GetTempPath(), "skagent-e2e-408-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir408);
        try
        {
            var store408 = new SessionStore(dir408);
            store408.AppendAttempt(1, 1, 1, "ok", 1200, 10, 0, error: null, finishReason: "stop");
            store408.AppendAttempt(1, 1, 2, "error", 5, 0, 0, error: "boom", finishReason: "length");
            store408.AppendAttempt(1, 2, 1, "ok", 300, 4, 1);   // 不传 finishReason：键仍在、值为 null
            store408.AppendNotice(1, 2, "warning", "工具参数可能不完整（finish_reason=length）");
            var lines408 = store408.LoadRawLines();

            var attempts408 = new List<JsonElement>();
            var notices408 = new List<JsonElement>();
            foreach (var l in lines408)
            {
                using var doc = JsonDocument.Parse(l);
                var role = doc.RootElement.TryGetProperty("role", out var r) ? r.GetString() : null;
                if (role == "assistant/attempt") attempts408.Add(doc.RootElement.Clone());
                else if (role == "notice") notices408.Add(doc.RootElement.Clone());
            }

            var okFinish408 = attempts408.Count == 3
                && attempts408[0].TryGetProperty("finishReason", out var fr0) && fr0.GetString() == "stop"
                && attempts408[1].TryGetProperty("finishReason", out var fr1) && fr1.GetString() == "length"
                && attempts408[1].TryGetProperty("error", out var er1) && er1.GetString() == "boom"
                && attempts408[2].TryGetProperty("finishReason", out var fr2) && fr2.ValueKind == JsonValueKind.Null;
            Console.WriteLine($"  attempt 记 finishReason（含 null 键）: {(okFinish408 ? "OK" : "FAIL")}");
            if (!okFinish408)
                Console.WriteLine($"    attempts={attempts408.Count} lines={lines408.Count}");

            var okNotice408 = notices408.Count == 1
                && SessionStore.IsMetadataRole("notice")
                && notices408[0].TryGetProperty("turn", out var nt) && nt.GetInt32() == 1
                && notices408[0].TryGetProperty("step", out var ns) && ns.GetInt32() == 2
                && notices408[0].TryGetProperty("level", out var nl) && nl.GetString() == "warning"
                && notices408[0].TryGetProperty("content", out var nc)
                && (nc.GetString() ?? "").Contains("工具参数可能不完整", StringComparison.Ordinal);
            Console.WriteLine($"  notice 行落盘且属元数据 role: {(okNotice408 ? "OK" : "FAIL")}");
            if (!okNotice408)
                Console.WriteLine($"    notices={notices408.Count}");

            var ok408 = okFinish408 && okNotice408;
            Console.WriteLine($"  【测试 3.408】{(ok408 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir408, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.409 交付验证闸门（DeliveryVerification）
    // -----------------------------------------------------------------
    static void TestDeliveryVerificationGate409()
    {
        Console.WriteLine("【测试 3.409】交付验证闸门：没验证 / 验证后又改 / 修 bug 没跑测试 / 清单陈旧");

        static DeliveryVerification.DeliveryState State409(
            bool ProjectWrites = true, bool WroteAfterSuccess = false, bool VerifiedThisTurn = false,
            bool TestPassedThisTurn = false, bool CanVerify = true, bool VerifyBudgetExhausted = false,
            bool BugFixTask = false, int TodoUnfinished = 0, bool TodoStale = false)
            => new(ProjectWrites, WroteAfterSuccess, VerifiedThisTurn, TestPassedThisTurn,
                CanVerify, VerifyBudgetExhausted, BugFixTask, TodoUnfinished, TodoStale);

        // ① 写了项目文件却没成功验证 → 拦下要求先验证
        var dUnverified409 = DeliveryVerification.NeedsRetry(
            "已完成。", false, 60, 150, State409());
        var okUnverified409 = dUnverified409 is { } du
            && du.Prompt.Contains("本轮改动了项目文件，但还没有一次成功的构建/测试", StringComparison.Ordinal)
            && du.Prompt.Contains("还剩 90 步", StringComparison.Ordinal)
            && du.ConsoleLine.Contains("要求先验证", StringComparison.Ordinal)
            && AgentService.IsInjectedPrompt(du.Prompt);
        Console.WriteLine($"  未验证 → 拦下: {(okUnverified409 ? "OK" : "FAIL")}");
        if (!okUnverified409) Console.WriteLine($"    decision={dUnverified409}");

        // ①b 修 bug 类的未验证提示强调必须 run_tests、只跑构建不算
        var dBugUnverified409 = DeliveryVerification.NeedsRetry(
            "已完成。", false, 60, 150, State409(BugFixTask: true));
        var okBugUnverified409 = dBugUnverified409 is { } dbu
            && dbu.Prompt.Contains("必须真的跑一次 `run_tests`", StringComparison.Ordinal)
            && dbu.Prompt.Contains("只跑构建不算", StringComparison.Ordinal);
        Console.WriteLine($"  修 bug 未验证提示强调 run_tests: {(okBugUnverified409 ? "OK" : "FAIL")}");

        // ② 验证通过后又改了文件 → 拦下要求复测
        var dStale409 = DeliveryVerification.NeedsRetry(
            "已完成。", false, 60, 150,
            State409(VerifiedThisTurn: true, WroteAfterSuccess: true, BugFixTask: true));
        var okStale409 = dStale409 is { } ds
            && ds.Prompt.Contains("上一次构建/测试通过之后你又改了文件——那次验证已经不代表当前代码", StringComparison.Ordinal)
            && ds.Prompt.Contains("尤其是修完测试暴露的 bug 后必须复测", StringComparison.Ordinal)
            && ds.ConsoleLine.Contains("要求复测", StringComparison.Ordinal)
            && AgentService.IsInjectedPrompt(ds.Prompt);
        Console.WriteLine($"  验证后又改 → 拦下复测: {(okStale409 ? "OK" : "FAIL")}");
        if (!okStale409) Console.WriteLine($"    decision={dStale409}");

        // ③ 修 bug 类任务只跑过构建、没跑测试 → 拦下要求先跑测试
        var dBugNoTest409 = DeliveryVerification.NeedsRetry(
            "已修复。", false, 60, 150, State409(VerifiedThisTurn: true, BugFixTask: true));
        var okBugNoTest409 = dBugNoTest409 is { } dbt
            && dbt.Prompt.Contains("这是修复/排查类任务：本轮只成功跑过构建", StringComparison.Ordinal)
            && dbt.ConsoleLine.Contains("要求先跑测试", StringComparison.Ordinal)
            && AgentService.IsInjectedPrompt(dbt.Prompt);
        Console.WriteLine($"  修 bug 只跑构建 → 拦下要求跑测试: {(okBugNoTest409 ? "OK" : "FAIL")}");
        if (!okBugNoTest409) Console.WriteLine($"    decision={dBugNoTest409}");

        // ④ 清单有未完成项且陈旧 → 提醒更新或说明
        var dTodo409 = DeliveryVerification.NeedsRetry(
            "已完成。", false, 60, 150,
            State409(ProjectWrites: false, CanVerify: false, TodoUnfinished: 2, TodoStale: true));
        var okTodo409 = dTodo409 is { } dt
            && dt.Prompt.Contains("任务清单还有 2 项未完成", StringComparison.Ordinal)
            && dt.Prompt.Contains("如果这些项其实都已经做完，请把它们标记为 completed 并简要说明", StringComparison.Ordinal)
            && AgentService.IsInjectedPrompt(dt.Prompt);
        Console.WriteLine($"  清单陈旧 → 提醒更新: {(okTodo409 ? "OK" : "FAIL")}");
        if (!okTodo409) Console.WriteLine($"    decision={dTodo409}");

        // ⑤ 放行条件：预算用尽 / 已注入耗尽 / 空回复 / 已拦过 / 不可验证 / 验证通过且未再改且非修 bug
        var okPass409 = DeliveryVerification.NeedsRetry("已完成。", true, 60, 150, State409()) is null
            && DeliveryVerification.NeedsRetry("已完成。", false, 150, 150, State409()) is null
            && DeliveryVerification.NeedsRetry("   ", false, 60, 150, State409()) is null
            && DeliveryVerification.NeedsRetry("已完成。", false, 60, 150, State409(), alreadyChecked: true) is null
            && DeliveryVerification.NeedsRetry("已完成。", false, 60, 150, State409(CanVerify: false)) is null
            && DeliveryVerification.NeedsRetry("已完成。", false, 60, 150, State409(VerifyBudgetExhausted: true)) is null
            && DeliveryVerification.NeedsRetry("已完成。", false, 60, 150, State409(VerifiedThisTurn: true, TestPassedThisTurn: true)) is null
            && DeliveryVerification.NeedsRetry("已完成。", false, 60, 150,
                State409(ProjectWrites: false, VerifiedThisTurn: true, TestPassedThisTurn: true)) is null
            && DeliveryVerification.NeedsRetry("已完成。", false, 60, 150,
                State409(VerifiedThisTurn: true, TestPassedThisTurn: true, BugFixTask: true)) is null
            && DeliveryVerification.NeedsRetry("已完成。", false, 60, 150,
                State409(ProjectWrites: false, CanVerify: false, TodoUnfinished: 2, TodoStale: false)) is null
            && DeliveryVerification.NeedsRetry("已完成。", false, 60, 150,
                State409(ProjectWrites: false, CanVerify: false, TodoUnfinished: 0, TodoStale: true)) is null;
        Console.WriteLine($"  放行条件（预算/空回复/已拦/不可验证/已验证）: {(okPass409 ? "OK" : "FAIL")}");
        if (!okPass409)
            Console.WriteLine($"    预算耗尽={DeliveryVerification.NeedsRetry("已完成。", true, 60, 150, State409())} "
                + $"步数用尽={DeliveryVerification.NeedsRetry("已完成。", false, 150, 150, State409())} "
                + $"空回复={DeliveryVerification.NeedsRetry("   ", false, 60, 150, State409())} "
                + $"已拦={DeliveryVerification.NeedsRetry("已完成。", false, 60, 150, State409(), true)} "
                + $"不可验证={DeliveryVerification.NeedsRetry("已完成。", false, 60, 150, State409(CanVerify: false))} "
                + $"验证预算={DeliveryVerification.NeedsRetry("已完成。", false, 60, 150, State409(VerifyBudgetExhausted: true))} "
                + $"已验证={DeliveryVerification.NeedsRetry("已完成。", false, 60, 150, State409(VerifiedThisTurn: true, TestPassedThisTurn: true))}");

        // ⑥ 修 bug 判定：看用户原话，不收泛化词
        var okBugFix409 = DeliveryVerification.LooksLikeBugFix("修复 MeterClient 的 float 提升 bug")
            && DeliveryVerification.LooksLikeBugFix("这个接口报错了，排查一下")
            && DeliveryVerification.LooksLikeBugFix("按钮点了不生效")
            && !DeliveryVerification.LooksLikeBugFix("帮我加一个导出 CSV 的功能")
            && !DeliveryVerification.LooksLikeBugFix("重构一下这个类")
            && !DeliveryVerification.LooksLikeBugFix("")
            && !DeliveryVerification.LooksLikeBugFix(null);
        Console.WriteLine($"  修 bug 判定（正反例）: {(okBugFix409 ? "OK" : "FAIL")}");

        // ⑦ 单一来源：NeedsRetry 产出的四条 Prompt 的首句都登记为注入文案
        var okInjected409 = AgentService.IsInjectedPrompt(
                "⚠ 上一次构建/测试通过之后你又改了文件——那次验证已经不代表当前代码，现在不能直接交付。")
            && AgentService.IsInjectedPrompt(
                "⚠ 这是修复/排查类任务：本轮只成功跑过构建（或未跑过），从未成功跑过一次测试——")
            && AgentService.IsInjectedPrompt("⚠ 任务清单还有 3 项未完成，并且已经很久没有更新过——")
            && !AgentService.IsInjectedPrompt("请帮我修复一个 bug");
        Console.WriteLine($"  四条注入文案均被 IsInjectedPrompt 识别: {(okInjected409 ? "OK" : "FAIL")}");

        var ok409 = okUnverified409 && okBugUnverified409 && okStale409 && okBugNoTest409
            && okTodo409 && okPass409 && okBugFix409 && okInjected409;
        Console.WriteLine($"  【测试 3.409】{(ok409 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.410 中断落盘 + 测试命令识别 + 清单计数 + delivery_verify 开关
    // -----------------------------------------------------------------
    static void TestInterruptedTurnAndGates410()
    {
        Console.WriteLine("【测试 3.410】turn/end interrupted 语义 + IsTestVerification + 清单计数 + delivery_verify 开关");

        // ① AppendTurnEnd：正常收尾不写 interrupted；中断收尾写 interrupted:true
        var okWrite410 = false;
        var dir410 = Path.Combine(Path.GetTempPath(), "skagent-e2e-410-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir410);
        try
        {
            var store410 = new SessionStore(dir410);
            store410.AppendTurnStart(1, "m");
            store410.AppendTurnEnd(1, "ok", 12, 2);
            store410.AppendTurnStart(2, "m");
            store410.AppendStepStart(2, 4);
            store410.AppendTurnEnd(2, "cancelled", 0, 4, interrupted: true);
            store410.AppendTurnStart(3, "m");
            store410.AppendTurnEnd(3, "ok", 5, 1);

            var ends410 = new List<JsonElement>();
            foreach (var l in store410.LoadRawLines())
            {
                using var doc = JsonDocument.Parse(l);
                if (doc.RootElement.TryGetProperty("role", out var r) && r.GetString() == "turn/end")
                    ends410.Add(doc.RootElement.Clone());
            }
            okWrite410 = ends410.Count == 3
                && !ends410[0].TryGetProperty("interrupted", out _)
                && ends410[1].TryGetProperty("interrupted", out var intr1) && intr1.ValueKind == JsonValueKind.True
                && ends410[1].TryGetProperty("outcome", out var oc1) && oc1.GetString() == "cancelled"
                && !ends410[2].TryGetProperty("interrupted", out _);
            Console.WriteLine($"  AppendTurnEnd 只在中断时写 interrupted:true: {(okWrite410 ? "OK" : "FAIL")}");
            if (!okWrite410) Console.WriteLine($"    ends={ends410.Count}");
        }
        finally
        {
            try { Directory.Delete(dir410, recursive: true); } catch { }
        }

        // ② DetectUnfinishedTurn：interrupted:true 的 turn/end 不关闭「最后一轮未完成」
        static string L410(object row) => JsonSerializer.Serialize(row);
        var interruptedLines410 = new List<string>
        {
            L410(new { role = "turn/start", ts = "2026-12-24T11:48:19+08:00", turn = 1, model = "m" }),
            L410(new { role = "turn/end", ts = "2026-12-24T11:48:29+08:00", turn = 1, outcome = "ok" }),
            L410(new { role = "turn/start", ts = "2026-12-24T11:49:01+08:00", turn = 2, model = "m" }),
            L410(new { role = "step/start", ts = "2026-12-24T11:49:02+08:00", turn = 2, step = 9 }),
            L410(new { role = "turn/end", ts = "2026-12-24T11:49:30+08:00", turn = 2, outcome = "cancelled", interrupted = true }),
        };
        var found410 = SessionTimeline.DetectUnfinishedTurn(interruptedLines410);
        var okUnfinished410 = found410 is { Turn: 2, Step: 9 };
        Console.WriteLine($"  中断的 turn/end 仍算未完成: {(okUnfinished410 ? "OK" : "FAIL")}");
        if (!okUnfinished410) Console.WriteLine($"    found={found410}");

        // ③ IsTestVerification：run_tests / 测试命令为真，构建命令为假
        var okTest410 = VerifyStaleness.IsTestVerification("run_tests", null)
            && VerifyStaleness.IsTestVerification("run_command", "dotnet test")
            && VerifyStaleness.IsTestVerification("run_command", "dotnet test SKAgent.slnx -c Release")
            && VerifyStaleness.IsTestVerification("run_command", "npm test")
            && VerifyStaleness.IsTestVerification("run_command", "npm run test")
            && VerifyStaleness.IsTestVerification("run_command", "pytest -q")
            && VerifyStaleness.IsTestVerification("run_command", "npx jest")
            && VerifyStaleness.IsTestVerification("wait_command", "cargo test")
            && !VerifyStaleness.IsTestVerification("run_build", null)
            && !VerifyStaleness.IsTestVerification("run_command", "dotnet build")
            && !VerifyStaleness.IsTestVerification("run_command", "npm run build")
            && !VerifyStaleness.IsTestVerification("run_command", null)
            && !VerifyStaleness.IsTestVerification("read_file", "dotnet test");
        Console.WriteLine($"  IsTestVerification 测试命令识别: {(okTest410 ? "OK" : "FAIL")}");
        if (!okTest410)
            Console.WriteLine($"    dotnet test={VerifyStaleness.IsTestVerification("run_command", "dotnet test")} "
                + $"run_build={VerifyStaleness.IsTestVerification("run_build", null)} "
                + $"read_file={VerifyStaleness.IsTestVerification("read_file", "dotnet test")}");

        // ④ UnfinishedCount / HasUnfinished
        var todos410 = new List<TodoPlugin.TodoItem>
        {
            new("完成 A", "completed"),
            new("进行 B", "in_progress"),
            new("待办 C", "pending"),
        };
        var okCount410 = StatusQueryNudge.UnfinishedCount(todos410) == 2
            && StatusQueryNudge.HasUnfinished(todos410)
            && StatusQueryNudge.UnfinishedCount(null) == 0
            && StatusQueryNudge.UnfinishedCount([]) == 0
            && StatusQueryNudge.UnfinishedCount([new TodoPlugin.TodoItem("完成", "completed")]) == 0
            && !StatusQueryNudge.HasUnfinished([new TodoPlugin.TodoItem("完成", "completed")]);
        Console.WriteLine($"  清单未完成计数: {(okCount410 ? "OK" : "FAIL")}");

        // ⑤ NudgeGate：delivery_verify 已登记、可关、别名可用、关掉后 Fire 返回 false
        NudgeGate.Reset();
        try
        {
            var info410 = NudgeGate.All.FirstOrDefault(n => n.Id == "delivery_verify");
            var okGate410 = info410 is { CanDisable: true }
                && NudgeGate.Allow("verify_delivery") && NudgeGate.Allow("delivery-verify")
                && NudgeGate.Format().Contains("delivery_verify", StringComparison.Ordinal);
            NudgeGate.Configure(["verify_delivery"], out var unknown410, out var protected410);
            var okOff410 = unknown410.Count == 0 && protected410.Count == 0
                && !NudgeGate.Allow("delivery_verify")
                && !NudgeGate.Fire("delivery_verify", true)
                && NudgeGate.Status("delivery_verify") is { Enabled: false, Skips: 1 };
            NudgeGate.Reset();
            var okGateAll410 = okGate410 && okOff410;
            Console.WriteLine($"  delivery_verify 登记 / 别名 / 可关闭: {(okGateAll410 ? "OK" : "FAIL")}");
            if (!okGateAll410) Console.WriteLine($"    info={info410 is not null} unknown={unknown410.Count} protected={protected410.Count}");
        }
        finally
        {
            NudgeGate.Reset();
        }

        var ok410 = okWrite410 && okUnfinished410 && okTest410 && okCount410;
        Console.WriteLine($"  【测试 3.410】{(ok410 ? "全部 OK" : "存在失败项")}\n");
    }
}
